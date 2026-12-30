using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

/// <summary>One filtered view. Only verified, non-self dependencies participate.</summary>
public sealed class ProjectMapCycleDetails
{
    internal ProjectMapNode[] Nodes { get; }
    internal Dictionary<string, int> ById { get; } = new(StringComparer.Ordinal);
    internal List<int>[] Adjacency { get; }
    internal int[] Components { get; }
    internal int[] Sizes { get; }
    private readonly Dictionary<int, IReadOnlyList<ProjectMapNode>> _members = [];
    private readonly Dictionary<int, IReadOnlyList<DependencyEdge>> _edges = [];
    private readonly Dictionary<string, DependencyEdge[]> _outgoing = new(StringComparer.Ordinal);
    private readonly HashSet<string> _duplicates;

    public ProjectMapCycleDetails(IReadOnlyList<ProjectMapNode> nodes, IReadOnlyList<DependencyEdge> edges,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Nodes = nodes.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray();
        var neighbors = new HashSet<int>[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            ById.Add(Nodes[i].Id, i);
            neighbors[i] = [];
        }
        var verified = new List<DependencyEdge>();
        foreach (var edge in edges)
        {
            ct.ThrowIfCancellationRequested();
            if (edge.Layer != DependencyLayer.Verified || !ById.TryGetValue(edge.SourceNodeId, out var u)
                || !ById.TryGetValue(edge.TargetNodeId, out var v) || u == v) continue;
            neighbors[u].Add(v);
            verified.Add(edge);
        }
        Adjacency = new List<int>[nodes.Count];
        for (var i = 0; i < neighbors.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            Adjacency[i] = neighbors[i].Order().ToList();
        }
        (Components, Sizes) = Tarjan(Adjacency, ct);
        _duplicates = Nodes.GroupBy(n => n.DisplayName, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var group in Nodes.Where(n => IsInCycle(n.Id)).GroupBy(n => Component(n.Id)))
            _members.Add(group.Key, Array.AsReadOnly(group.ToArray()));

        foreach (var group in verified.Where(e => Component(e.SourceNodeId) == Component(e.TargetNodeId))
                     .GroupBy(e => Component(e.SourceNodeId)))
        {
            ct.ThrowIfCancellationRequested();
            var ordered = group.OrderBy(e => e.SourceNodeId, StringComparer.Ordinal)
                .ThenBy(e => e.TargetNodeId, StringComparer.Ordinal).ThenBy(e => e.Id, StringComparer.Ordinal)
                .DistinctBy(e => e.Id, StringComparer.Ordinal).ToArray();
            _edges.Add(group.Key, Array.AsReadOnly(ordered));
            foreach (var source in ordered.GroupBy(e => e.SourceNodeId))
                _outgoing.Add(source.Key, source.ToArray());
        }
    }

    public int Component(string id) => ById.TryGetValue(id, out var i) ? Components[i] : -1;
    public bool IsInCycle(string id) => ById.TryGetValue(id, out var i) && Sizes[Components[i]] > 1;
    public IReadOnlyList<ProjectMapNode> Members(string id) => _members.GetValueOrDefault(Component(id)) ?? [];
    public IReadOnlyList<DependencyEdge> Edges(string id) => _edges.GetValueOrDefault(Component(id)) ?? [];

    public string Label(string id)
    {
        var node = Nodes[ById[id]];
        return _duplicates.Contains(node.DisplayName) ? $"{node.DisplayName} ({node.Path})" : node.DisplayName;
    }

    public IReadOnlyList<DependencyEdge> ShortestCycle(string start)
    {
        if (!IsInCycle(start)) return [];
        var queue = new Queue<string>();
        var parent = new Dictionary<string, DependencyEdge>(StringComparer.Ordinal);
        queue.Enqueue(start);
        while (queue.TryDequeue(out var current))
        {
            foreach (var edge in _outgoing[current])
            {
                if (edge.TargetNodeId == start)
                {
                    var path = new List<DependencyEdge> { edge };
                    while (current != start)
                    {
                        var previous = parent[current];
                        path.Add(previous);
                        current = previous.SourceNodeId;
                    }
                    path.Reverse();
                    return path;
                }
                if (parent.TryAdd(edge.TargetNodeId, edge)) queue.Enqueue(edge.TargetNodeId);
            }
        }
        return [];
    }

    private static (int[], int[]) Tarjan(List<int>[] adj, CancellationToken ct)
    {
        var discovery = new int[adj.Length];
        var low = new int[adj.Length];
        var component = new int[adj.Length];
        Array.Fill(component, -1);
        var sizes = new List<int>();
        var active = new Stack<int>();
        var frames = new Stack<(int Node, int Next)>();
        var time = 0;
        for (var root = 0; root < adj.Length; root++)
        {
            if (discovery[root] != 0) continue;
            frames.Push((root, 0));
            while (frames.TryPop(out var frame))
            {
                ct.ThrowIfCancellationRequested();
                var (v, next) = frame;
                if (next == 0)
                {
                    discovery[v] = low[v] = ++time;
                    active.Push(v);
                }
                if (next < adj[v].Count)
                {
                    var w = adj[v][next];
                    frames.Push((v, next + 1));
                    if (discovery[w] == 0) frames.Push((w, 0));
                    else if (component[w] < 0) low[v] = Math.Min(low[v], discovery[w]);
                    continue;
                }

                // Resume the parent only after all child edges have been examined.
                if (frames.TryPeek(out var parent)) low[parent.Node] = Math.Min(low[parent.Node], low[v]);
                if (low[v] != discovery[v]) continue;
                var count = 0;
                int member;
                do
                {
                    member = active.Pop();
                    component[member] = sizes.Count;
                    count++;
                } while (member != v);
                sizes.Add(count);
            }
        }
        return (component, sizes.ToArray());
    }
}
