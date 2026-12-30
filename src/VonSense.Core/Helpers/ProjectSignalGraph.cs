using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

public static class ProjectSignalGraph
{
    public static int Threshold(IEnumerable<int> degrees, bool file, bool partial)
    {
        var sorted = degrees.Order().ToArray();
        return Math.Max(file ? 3 : 2, partial || sorted.Length < 20 ? 0 : sorted[(sorted.Length * 9 - 1) / 10]);
    }

    public static bool FileLink(DependencyEvidence e) => !e.IsProjectLevelOnly && e.TargetFile != null &&
        e.Kind != DependencyReferenceKind.CSharpUsingCandidate &&
        !e.TargetFile.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static HashSet<string> Downstream(IEnumerable<(string Source, string Target)> links, IEnumerable<string> roots)
    {
        var adjacency = links.ToLookup(e => e.Source, e => e.Target, StringComparer.Ordinal);
        var seen = roots.ToHashSet(StringComparer.Ordinal);
        var queue = new Queue<string>(seen);
        while (queue.TryDequeue(out var id))
            foreach (var next in adjacency[id])
                if (seen.Add(next)) queue.Enqueue(next);
        return seen;
    }

    public static HashSet<string> Reach(ProjectMapSnapshot snapshot, SignalSubject root, bool candidates)
    {
        if (snapshot.Signals is not { } index) return [];
        var links = index.Links.Where(e => candidates || e.Layer == DependencyLayer.Verified);
        if (root.Kind == ProjectMapNodeKind.Module || root.Kind == ProjectMapNodeKind.File &&
            root.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            var module = root.Kind == ProjectMapNodeKind.Module
                ? snapshot.Modules.FirstOrDefault(m => m.Path == root.Path)?.Id : snapshot.FileToModuleId.GetValueOrDefault(root.Path);
            var reached = module == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : Downstream(links.Select(e => (e.SourceModuleId, e.TargetModuleId)), [module]);
            if (root.Kind == ProjectMapNodeKind.File) reached.Add("file:" + root.Path);
            return reached;
        }
        var seeds = root.Kind == ProjectMapNodeKind.File ? [root.Path] :
            snapshot.FileToModuleId.Keys.Where(p => ProjectMapGraphBuilder.IsPathInDirectory(p, root.Path)).ToArray();
        var paths = Downstream(links.Where(FileLink).Select(e => (e.SourceFile, e.TargetFile!)), seeds);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            ids.Add("file:" + path);
            if (snapshot.FileToModuleId.TryGetValue(path, out var module)) ids.Add(module);
            foreach (var parent in Parents(path)) ids.Add("dir:" + parent);
        }
        return ids;
    }

    internal static IEnumerable<string> Parents(string path)
    {
        for (int i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
            yield return path[..i];
    }

    // Keep all reachable edge witnesses, including cycles and cross edges, independent of canvas limits.
    public static IReadOnlyList<SignalEvidence> ChainEvidence(ProjectMapSnapshot snapshot, SignalSubject root, bool candidates)
    {
        if (snapshot.Signals == null) return [];
        bool module = root.Kind == ProjectMapNodeKind.Module ||
            root.Kind == ProjectMapNodeKind.File && root.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
        var verified = Reach(snapshot,root,false);
        var reachable = candidates ? Reach(snapshot,root,true) : verified;
        var result = new List<SignalEvidence>();
        var seen = new HashSet<(string,string,DependencyLayer)>();
        foreach (var e in snapshot.Signals.Links.OrderBy(e => e.Layer).ThenBy(e => e.SourceFile,StringComparer.Ordinal).ThenBy(e => e.LineNumber))
        {
            if (!module && !FileLink(e) || !candidates && e.Layer == DependencyLayer.Candidate) continue;
            var source = module ? e.SourceModuleId : "file:" + e.SourceFile;
            var target = module ? e.TargetModuleId : "file:" + e.TargetFile;
            if (source == target || !reachable.Contains(source) || !seen.Add((source,target,e.Layer))) continue;
            result.Add(new(SignalKind.Entry,e.SourceFile,e.LineNumber,
                e.Layer == DependencyLayer.Candidate || !verified.Contains(source) ? "Possible" : "Verified",
                Detail: "→ " + (module ? e.TargetModuleId : e.TargetFile)));
        }
        return result;
    }
}
