namespace ChaseDB.Engine;

/// <summary>Turns the path a B+ tree lookup took into something the playground can draw.</summary>
internal static class Trace
{
    public static IndexTrace Build(Index index, string lookup, object? key, bool isRange)
    {
        var tree = index.Tree;
        var path = tree.LastPath;
        var levels = new List<TraceLevel>();

        for (int depth = 0; depth < path.Count; depth++)
        {
            var node = path[depth];
            if (!node.IsLeaf)
            {
                var next = depth + 1 < path.Count ? path[depth + 1] : null;
                int child = next is null ? 0 : node.Children.IndexOf(next);
                string where = key is null && isRange
                    ? "no lower bound, so take the leftmost branch"
                    : child == 0 ? $"{Values.Display(key)} < {Values.Display(node.Keys[0])}"
                    : child == node.Keys.Count ? $"{Values.Display(key)} ≥ {Values.Display(node.Keys[^1])}"
                    : $"{Values.Display(node.Keys[child - 1])} ≤ {Values.Display(key)} < {Values.Display(node.Keys[child])}";
                levels.Add(new TraceLevel(depth, false, node.Keys.Count,
                    Window(node.Keys, child - 1, child),
                    $"{where} → go down to child {child + 1} of {node.Children.Count}"));
            }
            else
            {
                int pos = LowerBound(node.Keys, key);
                bool found = pos < node.Keys.Count && Values.Compare(node.Keys[pos], key) == 0;
                string note = isRange
                    ? $"start of the range: read leaves left to right until the condition stops matching"
                    : found
                        ? $"found {Values.Display(key)} → {node.RowIds[pos].Count:N0} matching row{(node.RowIds[pos].Count == 1 ? "" : "s")}"
                        : $"{Values.Display(key)} is not in this leaf, so no rows match";
                int hit = found || (isRange && pos < node.Keys.Count) ? pos : -1;
                levels.Add(new TraceLevel(depth, true, node.Keys.Count,
                    Window(node.Keys, hit, hit, center: pos), note));
            }
        }

        return new IndexTrace(index.Name, index.Table.Name, index.ColumnName, lookup,
            tree.Height, tree.KeyCount, tree.NodeCount(), levels);
    }

    /// <summary>A few keys around the interesting position, with "…" for the rest.</summary>
    private static List<TraceKey> Window(List<object?> keys, int highlightA, int highlightB, int? center = null)
    {
        int c = center ?? Math.Max(highlightA, 0);
        int from = Math.Max(0, c - 2), to = Math.Min(keys.Count - 1, c + 2);
        var result = new List<TraceKey>();
        if (from > 0) result.Add(new TraceKey($"… {from} more", false));
        for (int i = from; i <= to; i++)
            result.Add(new TraceKey(Values.Display(keys[i]), i == highlightA || i == highlightB));
        if (to < keys.Count - 1) result.Add(new TraceKey($"{keys.Count - 1 - to} more …", false));
        return result;
    }

    private static int LowerBound(List<object?> keys, object? key)
    {
        int lo = 0, hi = keys.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Values.Compare(keys[mid], key) < 0) lo = mid + 1; else hi = mid;
        }
        return lo;
    }
}
