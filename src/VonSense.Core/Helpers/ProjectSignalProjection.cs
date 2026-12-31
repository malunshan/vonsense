using VonSense.Core.Models;
using static VonSense.Core.Models.ProjectMapNodeKind;

namespace VonSense.Core.Helpers;

public static class ProjectSignalProjection
{
    public const SignalKind SummarySources = SignalKind.Complexity | SignalKind.Risk;
    private const int MaxContainerDescendantEvidence = 256;

    public static SignalIndex Build(ProjectMapSnapshot snapshot, IReadOnlyDictionary<string, ContentFacts> facts,
        IReadOnlyList<DependencyEvidence> head, bool includeAll, bool partial)
    {
        var isPartial = partial;
        var all = snapshot.AllFiles.Where(f => !f.IsDeleted && !f.IsConflicted).Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var total = all.Count;
        if (!includeAll) all.RemoveWhere(ProjectSignalScope.IsExcluded);
        var modules = snapshot.Modules.ToDictionary(m => m.Id, m => new SignalSubject(m.Kind, m.Path));
        var validModules = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in all)
        {
            if (snapshot.FileToModuleId.TryGetValue(path, out var id)) validModules.Add(id);
        }
        var links = head.Where(e => e.Side == DiffSide.Right && e.DiffKind != DependencyDiffKind.Removed &&
            all.Contains(e.SourceFile) &&
            (e.TargetFile == null
                ? validModules.Contains(e.TargetModuleId) && modules.ContainsKey(e.TargetModuleId)
                : all.Contains(e.TargetFile))).Take(60001).ToList();
        if (links.Count > 60000) { isPartial = true; links.RemoveAt(60000); }
        var items = new Dictionary<SignalSubject,List<SignalEvidence>>();
        int remaining = 12000;
        long estimated = links.Count * 8L;
        void Add(SignalSubject subject, SignalEvidence ev)
        {
            estimated += 176 + 2L * (ev.Detail?.Length ?? 0);
            if (remaining-- <= 0 || estimated > 4 * 1024 * 1024) { isPartial = true; return; }
            if (!items.TryGetValue(subject, out var list)) items[subject] = list = [];
            list.Add(ev);
        }
        foreach (var (path, content) in facts.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (!all.Contains(path)) continue;
            isPartial |= content.Partial;
            foreach (var ev in content.Items.OrderByDescending(e => e.Strong))
            {
                var target = path;
                if (ev.Rule == "Bin" && ev.Detail != null)
                {
                    var dir = ProjectMapGraphBuilder.GetParentDirectory(path);
                    target = (dir.Length == 0 ? "" : dir + "/") + ev.Detail;
                    if (!all.Contains(target)) continue;
                }
                Add(new(ProjectMapNodeKind.File, target), ev with { Path = path });
            }
        }

        var incoming = new Dictionary<SignalSubject,Dictionary<string,DependencyEvidence>>();
        int linkBudget = 60000;
        void Link(SignalSubject target, string source, DependencyEvidence e)
        {
            if (--linkBudget < 0) { isPartial = true; return; }
            if (!incoming.TryGetValue(target, out var map)) incoming[target] = map = new(StringComparer.Ordinal);
            map.TryAdd(source, e);
        }
        foreach (var e in links)
        {
            if (e.Layer != DependencyLayer.Verified || e.Kind == DependencyReferenceKind.CSharpUsingCandidate) continue;
            if (e.SourceModuleId != e.TargetModuleId && modules.TryGetValue(e.TargetModuleId, out var module) &&
                (module.Kind == Module || e.IsProjectLevelOnly))
                Link(module, e.SourceModuleId, e);
            if (!ProjectSignalGraph.FileLink(e) || e.SourceFile == e.TargetFile) continue;
            Link(new(ProjectMapNodeKind.File, e.TargetFile!), e.SourceFile, e);
            foreach (var dir in ProjectSignalGraph.Parents(e.TargetFile!).Take(64))
            {
                if (ProjectMapGraphBuilder.IsPathInDirectory(e.SourceFile, dir)) break;
                Link(new(ProjectMapNodeKind.Directory, dir), e.SourceModuleId == e.TargetModuleId
                    ? ProjectMapGraphBuilder.GetParentDirectory(e.SourceFile) : e.SourceModuleId, e);
            }
        }
        static string Group(SignalSubject s) => s.Kind switch
        {
            Module => "module", ProjectMapNodeKind.Directory => "d" + s.Path.Count(c => c == '/'),
            _ => Path.GetExtension(s.Path).ToLowerInvariant() is ".js" or ".ts" or ".tsx" or ".jsx" or ".mjs" or ".cjs" or ".mts" or ".cts" ? "js" : "cpp"
        };
        var population = new HashSet<SignalSubject>();
        foreach (var path in all)
        {
            if (snapshot.FileToModuleId.TryGetValue(path, out var id) && modules.TryGetValue(id, out var m)) population.Add(m);
            if (!facts.ContainsKey(path) || path.EndsWith(".py", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            population.Add(new(ProjectMapNodeKind.File, path));
            foreach (var d in ProjectSignalGraph.Parents(path).Take(64)) population.Add(new(ProjectMapNodeKind.Directory, d));
        }
        population.UnionWith(incoming.Keys);
        foreach (var group in population.GroupBy(Group))
        {
            var min = ProjectSignalGraph.Threshold(group.Select(s => incoming.GetValueOrDefault(s)?.Count ?? 0),
                group.Key is "cpp" or "js", isPartial);
            foreach (var subject in group)
                if (incoming.TryGetValue(subject, out var sources) && sources.Count >= min)
                    foreach (var ev in sources.Values)
                        Add(subject, new(SignalKind.Hub, ev.SourceFile, ev.LineNumber, "Hub", Score: sources.Count, Detail: ev.TargetFile));
        }
        var nodes = items.ToDictionary(p => p.Key, p =>
        {
            var icons = p.Value.Where(e => e.Strong).Aggregate(SignalKind.All, (k,e) => k | e.Kind);
            return new NodeSignals(icons, icons, p.Value, Automatic: icons.HasFlag(SignalKind.Entry));
        });
        return new(includeAll, total - all.Count, isPartial, nodes, links);
    }

    public static SignalIndex WithMarks(ProjectMapSnapshot snapshot, SignalIndex raw, IEnumerable<ProjectMark> marks)
    {
        var nodes = new Dictionary<SignalSubject,NodeSignals>(raw.Nodes);
        var modules = snapshot.Modules.ToDictionary(m => m.Id, m => new SignalSubject(m.Kind,m.Path));
        foreach (var mark in marks)
        {
            var s = mark.Subject;
            var n = raw.Get(s);
            var evidence = new List<SignalEvidence>(n.Evidence.Count + 2);
            var hadAutoEntry = false;
            foreach (var e in n.Evidence)
            {
                if (e.Kind == SignalKind.Entry && mark.SuppressAuto)
                {
                    hadAutoEntry = true;
                    evidence.Add(e with { Rule = "SuppressedAuto", Strong = false });
                }
                else
                {
                    evidence.Add(e);
                }
            }
            if (mark.SuppressAuto && !hadAutoEntry)
                evidence.Add(new(SignalKind.Entry, s.Path, 0, "SuppressedAuto", Strong: false));
            if (mark.Role != ManualRole.None)
                evidence.Add(new(SignalKind.Entry, s.Path, 0, mark.Role.ToString()));
            var flags = n.Icons & ~SignalKind.Entry;
            if (evidence.Any(e => e.Kind == SignalKind.Entry && e.Strong)) flags |= SignalKind.Entry;
            nodes[s] = n with { Icons = flags, Matches = flags, Evidence = evidence, Mark = mark };
        }

        var existingDirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in snapshot.FileToModuleId.Keys)
            foreach (var d in ProjectSignalGraph.Parents(path).Take(64)) existingDirs.Add(d);
        foreach (var m in modules.Values)
            if (m.Kind == ProjectMapNodeKind.Directory) existingDirs.Add(m.Path);

        var aggregates = new Dictionary<SignalSubject, ContainerAggregate>();
        ContainerAggregate GetAgg(SignalSubject parent)
        {
            if (!aggregates.TryGetValue(parent, out var agg))
                aggregates[parent] = agg = new();
            return agg;
        }

        var fileNodes = nodes
            .Where(p => p.Key.Kind == ProjectMapNodeKind.File && snapshot.FileToModuleId.ContainsKey(p.Key.Path))
            .OrderByDescending(p => p.Value.Evidence.Where(e => e.Strong && (e.Kind & SummarySources) != 0).Select(e => e.Score).DefaultIfEmpty(0).Max())
            .ThenBy(p => p.Key.Path, StringComparer.Ordinal)
            .ToArray();

        foreach (var (s, n) in fileNodes)
        {
            var hasSummary = (n.Icons & SummarySources) != 0;
            SignalEvidence[]? summaryEvidence = hasSummary
                ? n.Evidence.Where(e => e.Strong && (e.Kind & SummarySources) != 0).ToArray()
                : null;
            if (n.Icons == SignalKind.All && !hasSummary) continue;

            void AddFileToParent(SignalSubject parent)
            {
                var agg = GetAgg(parent);
                agg.Matches |= n.Icons;
                if (!hasSummary) return;
                agg.AffectedFiles.Add(s.Path);
                if (summaryEvidence is null) return;
                foreach (var ev in summaryEvidence)
                {
                    if (agg.DescendantEvidence.Count >= MaxContainerDescendantEvidence) break;
                    if (agg.SeenEvidence.Add(ev)) agg.DescendantEvidence.Add(ev);
                }
            }

            foreach (var d in ProjectSignalGraph.Parents(s.Path).Take(64))
                AddFileToParent(new(ProjectMapNodeKind.Directory, d));
            if (snapshot.FileToModuleId.TryGetValue(s.Path, out var id) && modules.TryGetValue(id, out var m) &&
                (m.Kind == Module || m.Path.Length == 0))
                AddFileToParent(m);
        }

        foreach (var (s, n) in nodes)
        {
            if (s.Kind != ProjectMapNodeKind.Directory || n.Icons == SignalKind.All || !existingDirs.Contains(s.Path)) continue;
            foreach (var d in ProjectSignalGraph.Parents(s.Path).Take(64))
                GetAgg(new(ProjectMapNodeKind.Directory, d)).Matches |= n.Icons;
            foreach (var owner in modules.Values.Where(x => x.Kind == Module && ProjectMapGraphBuilder.IsPathInDirectory(s.Path, x.Path)))
                GetAgg(owner).Matches |= n.Icons;
        }

        foreach (var (s, agg) in aggregates)
        {
            var own = nodes.GetValueOrDefault(s) ?? NodeSignals.Empty;
            var count = agg.AffectedFiles.Count;
            var icons = own.Icons | (count > 0 ? SignalKind.Summary : 0);
            var matches = icons | agg.Matches;
            var evidence = agg.DescendantEvidence.Count == 0
                ? own.Evidence
                : own.Evidence.Concat(agg.DescendantEvidence).ToArray();
            nodes[s] = own with
            {
                Icons = icons,
                Matches = matches,
                Affected = count,
                Evidence = evidence
            };
        }
        return raw with { Nodes = nodes };
    }

    private sealed class ContainerAggregate
    {
        public SignalKind Matches;
        public HashSet<string> AffectedFiles { get; } = new(StringComparer.Ordinal);
        public List<SignalEvidence> DescendantEvidence { get; } = [];
        public HashSet<SignalEvidence> SeenEvidence { get; } = [];
    }
}
