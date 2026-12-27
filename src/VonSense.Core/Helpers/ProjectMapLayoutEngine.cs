using VonSense.Core.Models;

namespace VonSense.Core.Helpers;

/// <summary>
/// 确定性项目地图布局引擎：仅依据 Verified 实线边先做 Tarjan SCC 收缩，再按 DAG 最长路径分层，
/// 最后使用两轮重心排序 + 稳定 ID 字典序消除随机抖动。
/// </summary>
public static class ProjectMapLayoutEngine
{
    public const double NodeWidth = 192.0;
    public const double ModuleNodeHeight = 68.0;
    public const double DirectoryNodeHeight = 64.0;
    public const double FileNodeHeight = 50.0;
    public const double NodeHeight = DirectoryNodeHeight;
    public const double HorizontalGap = 84.0;
    public const double VerticalGap = 28.0;
    public const double CanvasPadding = 36.0;

    public static double GetNodeHeight(ProjectMapNodeKind kind) => kind switch
    {
        ProjectMapNodeKind.Module => ModuleNodeHeight,
        ProjectMapNodeKind.Directory => DirectoryNodeHeight,
        ProjectMapNodeKind.File => FileNodeHeight,
        _ => DirectoryNodeHeight
    };

    public static ProjectMapLayoutResult ComputeLayout(
        IReadOnlyList<ProjectMapNode> nodes,
        IReadOnlyList<DependencyEdge> edges)
    {
        if (nodes.Count == 0)
        {
            return new ProjectMapLayoutResult([], [], 0, 0, 0);
        }

        var orderedNodes = nodes.OrderBy(n => n.Id, StringComparer.Ordinal).ToArray();
        var indexById = new Dictionary<string, int>(orderedNodes.Length, StringComparer.Ordinal);
        for (var i = 0; i < orderedNodes.Length; i++)
        {
            indexById[orderedNodes[i].Id] = i;
        }

        // 1. 仅使用 Verified 边构造确定性有向邻接表（候选虚线层绝不参与循环与分层）
        var adj = new List<int>[orderedNodes.Length];
        for (var i = 0; i < orderedNodes.Length; i++) adj[i] = [];

        foreach (var edge in edges)
        {
            if (edge.Layer != DependencyLayer.Verified)
            {
                continue;
            }

            if (indexById.TryGetValue(edge.SourceNodeId, out var u) &&
                indexById.TryGetValue(edge.TargetNodeId, out var v) &&
                u != v &&
                !adj[u].Contains(v))
            {
                adj[u].Add(v);
            }
        }

        for (var i = 0; i < adj.Length; i++)
        {
            adj[i].Sort();
        }

        // 2. Tarjan 强连通分量收缩
        var sccOfNode = ComputeTarjanScc(orderedNodes.Length, adj, out var sccCount, out var sccSizes);
        var cycleCount = sccSizes.Count(s => s > 1);

        // 3. 构造收缩后的 DAG 并计算最长路径分层（A -> B 表示 A 依赖 B：A 在左层，B 在右层）
        var dagAdj = new HashSet<int>[sccCount];
        var inDegree = new int[sccCount];
        for (var c = 0; c < sccCount; c++) dagAdj[c] = [];

        for (var u = 0; u < orderedNodes.Length; u++)
        {
            var cu = sccOfNode[u];
            foreach (var v in adj[u])
            {
                var cv = sccOfNode[v];
                if (cu != cv && dagAdj[cu].Add(cv))
                {
                    inDegree[cv]++;
                }
            }
        }

        var sccLayer = new int[sccCount];
        var queue = new SortedSet<int>();
        for (var c = 0; c < sccCount; c++)
        {
            if (inDegree[c] == 0) queue.Add(c);
        }

        while (queue.Count > 0)
        {
            var c = queue.Min;
            queue.Remove(c);
            foreach (var next in dagAdj[c].OrderBy(x => x))
            {
                if (sccLayer[next] < sccLayer[c] + 1)
                {
                    sccLayer[next] = sccLayer[c] + 1;
                }

                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Add(next);
                }
            }
        }

        // 将孤立无边节点紧凑排在最左侧（或按数量换行），保持可读性
        var maxLayer = sccLayer.Length > 0 ? sccLayer.Max() : 0;
        var layers = new List<int>[maxLayer + 1];
        for (var l = 0; l <= maxLayer; l++) layers[l] = [];
        for (var i = 0; i < orderedNodes.Length; i++)
        {
            layers[sccLayer[sccOfNode[i]]].Add(i);
        }

        // 若单层节点数过多（如全部是孤立节点且超过 8 个），按列网格拆行避免画布过高
        var layoutNodes = new ProjectMapLayoutNode[orderedNodes.Length];
        if (maxLayer == 0 && layers[0].Count > 6)
        {
            var cols = (int)Math.Ceiling(Math.Sqrt(layers[0].Count));
            var rows = (layers[0].Count + cols - 1) / cols;
            var rowHeights = new double[rows];
            for (var idx = 0; idx < layers[0].Count; idx++)
            {
                var row = idx / cols;
                var h = GetNodeHeight(orderedNodes[layers[0][idx]].Kind);
                if (h > rowHeights[row]) rowHeights[row] = h;
            }

            var rowTops = new double[rows];
            var curY = CanvasPadding;
            for (var r = 0; r < rows; r++)
            {
                rowTops[r] = curY;
                curY += rowHeights[r] + VerticalGap;
            }

            for (var idx = 0; idx < layers[0].Count; idx++)
            {
                var nodeIdx = layers[0][idx];
                var col = idx % cols;
                var row = idx / cols;
                var nodeH = GetNodeHeight(orderedNodes[nodeIdx].Kind);
                var x = CanvasPadding + col * (NodeWidth + HorizontalGap * 0.65);
                var y = rowTops[row] + (rowHeights[row] - nodeH) * 0.5;
                var cid = sccOfNode[nodeIdx];
                layoutNodes[nodeIdx] = new ProjectMapLayoutNode(
                    orderedNodes[nodeIdx], x, y, NodeWidth, nodeH, col, cid, sccSizes[cid] > 1);
            }
        }
        else
        {
            // 4. 同层确定性重心交叉最小化（2 轮正反扫描）
            var revAdj = new List<int>[orderedNodes.Length];
            for (var i = 0; i < orderedNodes.Length; i++) revAdj[i] = [];
            for (var u = 0; u < orderedNodes.Length; u++)
            {
                foreach (var v in adj[u]) revAdj[v].Add(u);
            }

            var rankInLayer = new double[orderedNodes.Length];
            for (var l = 0; l <= maxLayer; l++)
            {
                layers[l].Sort((a, b) =>
                {
                    var cmp = sccOfNode[a].CompareTo(sccOfNode[b]);
                    return cmp != 0 ? cmp : string.CompareOrdinal(orderedNodes[a].Id, orderedNodes[b].Id);
                });
                AssignRanks(layers[l], rankInLayer);
            }

            for (var iter = 0; iter < 2; iter++)
            {
                for (var l = 1; l <= maxLayer; l++)
                {
                    SortLayerByBarycenter(layers[l], revAdj, rankInLayer, orderedNodes);
                    AssignRanks(layers[l], rankInLayer);
                }

                for (var l = maxLayer - 1; l >= 0; l--)
                {
                    SortLayerByBarycenter(layers[l], adj, rankInLayer, orderedNodes);
                    AssignRanks(layers[l], rankInLayer);
                }
            }

            var colHeights = new double[maxLayer + 1];
            double maxColHeight = 0;
            for (var l = 0; l <= maxLayer; l++)
            {
                var col = layers[l];
                if (col.Count == 0) continue;
                double sumH = (col.Count - 1) * VerticalGap;
                foreach (var nodeIdx in col)
                {
                    sumH += GetNodeHeight(orderedNodes[nodeIdx].Kind);
                }

                colHeights[l] = sumH;
                if (sumH > maxColHeight) maxColHeight = sumH;
            }

            for (var l = 0; l <= maxLayer; l++)
            {
                var col = layers[l];
                if (col.Count == 0) continue;
                var curY = CanvasPadding + (maxColHeight - colHeights[l]) * 0.5;
                var x = CanvasPadding + l * (NodeWidth + HorizontalGap);

                for (var row = 0; row < col.Count; row++)
                {
                    var nodeIdx = col[row];
                    var nodeH = GetNodeHeight(orderedNodes[nodeIdx].Kind);
                    var cid = sccOfNode[nodeIdx];
                    layoutNodes[nodeIdx] = new ProjectMapLayoutNode(
                        orderedNodes[nodeIdx], x, curY, NodeWidth, nodeH, l, cid, sccSizes[cid] > 1);
                    curY += nodeH + VerticalGap;
                }
            }
        }

        // 5. 生成每条边（含 Verified 与 Candidate 虚线边）的三次贝塞尔路由
        var layoutEdges = new List<ProjectMapLayoutEdge>(edges.Count);
        foreach (var edge in edges.OrderBy(e => e.Layer).ThenBy(e => e.Id, StringComparer.Ordinal))
        {
            if (!indexById.TryGetValue(edge.SourceNodeId, out var u) ||
                !indexById.TryGetValue(edge.TargetNodeId, out var v))
            {
                continue;
            }

            var src = layoutNodes[u];
            var dst = layoutNodes[v];
            var sameSccCycle = src.SccId == dst.SccId && src.IsInCycle;
            var isBackEdge = sameSccCycle || dst.X <= src.X;

            double sx, sy, c1x, c1y, c2x, c2y, ex, ey;
            if (!isBackEdge)
            {
                sx = src.X + src.Width;
                sy = src.Y + src.Height * 0.5;
                ex = dst.X;
                ey = dst.Y + dst.Height * 0.5;
                var dx = Math.Max(32.0, (ex - sx) * 0.48);
                c1x = sx + dx;
                c1y = sy;
                c2x = ex - dx;
                c2y = ey;
            }
            else if (Math.Abs(src.X - dst.X) < 1.0)
            {
                // 同列节点（如 SCC 环内边）：从右侧弯弧连线，避免穿过节点主体
                sx = src.X + src.Width;
                sy = src.Y + src.Height * 0.5;
                ex = dst.X + dst.Width;
                ey = dst.Y + dst.Height * 0.5;
                var bulge = Math.Clamp(Math.Abs(ey - sy) * 0.35 + 36.0, 36.0, 90.0);
                c1x = sx + bulge;
                c1y = sy;
                c2x = ex + bulge;
                c2y = ey;
            }
            else
            {
                // 反向边：从上方绕弧回连
                sx = src.X + src.Width * 0.5;
                sy = src.Y;
                ex = dst.X + dst.Width * 0.5;
                ey = dst.Y;
                var lift = Math.Min(src.Y, dst.Y) - 42.0;
                c1x = sx;
                c1y = lift;
                c2x = ex;
                c2y = lift;
            }

            layoutEdges.Add(new ProjectMapLayoutEdge(edge, sx, sy, c1x, c1y, c2x, c2y, ex, ey, isBackEdge));
        }

        var contentW = layoutNodes.Max(n => n.X + n.Width) + CanvasPadding * 2;
        var contentH = layoutNodes.Max(n => n.Y + n.Height) + CanvasPadding * 2;
        return new ProjectMapLayoutResult(layoutNodes, layoutEdges, contentW, contentH, cycleCount);
    }

    private static void AssignRanks(List<int> layer, double[] ranks)
    {
        for (var i = 0; i < layer.Count; i++)
        {
            ranks[layer[i]] = i;
        }
    }

    private static void SortLayerByBarycenter(
        List<int> layer,
        List<int>[] neighbors,
        double[] ranks,
        ProjectMapNode[] orderedNodes)
    {
        var scores = new Dictionary<int, double>(layer.Count);
        foreach (var nodeIdx in layer)
        {
            var nb = neighbors[nodeIdx];
            if (nb.Count == 0)
            {
                scores[nodeIdx] = ranks[nodeIdx];
            }
            else
            {
                double sum = 0;
                foreach (var n in nb) sum += ranks[n];
                scores[nodeIdx] = sum / nb.Count;
            }
        }

        layer.Sort((a, b) =>
        {
            var cmp = scores[a].CompareTo(scores[b]);
            return cmp != 0 ? cmp : string.CompareOrdinal(orderedNodes[a].Id, orderedNodes[b].Id);
        });
    }

    private static int[] ComputeTarjanScc(int n, List<int>[] adj, out int sccCount, out int[] sccSizes)
    {
        var index = 0;
        var indices = new int[n];
        Array.Fill(indices, -1);
        var lowlink = new int[n];
        var onStack = new bool[n];
        var stack = new Stack<int>();
        var sccOfNode = new int[n];
        var sizes = new List<int>();

        for (var v = 0; v < n; v++)
        {
            if (indices[v] == -1)
            {
                StrongConnect(v);
            }
        }

        sccCount = sizes.Count;
        sccSizes = sizes.ToArray();
        return sccOfNode;

        void StrongConnect(int v)
        {
            indices[v] = index;
            lowlink[v] = index;
            index++;
            stack.Push(v);
            onStack[v] = true;

            foreach (var w in adj[v])
            {
                if (indices[w] == -1)
                {
                    StrongConnect(w);
                    if (lowlink[w] < lowlink[v]) lowlink[v] = lowlink[w];
                }
                else if (onStack[w])
                {
                    if (indices[w] < lowlink[v]) lowlink[v] = indices[w];
                }
            }

            if (lowlink[v] == indices[v])
            {
                var cid = sizes.Count;
                var size = 0;
                while (true)
                {
                    var w = stack.Pop();
                    onStack[w] = false;
                    sccOfNode[w] = cid;
                    size++;
                    if (w == v) break;
                }

                sizes.Add(size);
            }
        }
    }
}
