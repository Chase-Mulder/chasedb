namespace ChaseDB.Engine;

/// <summary>
/// A B+ tree mapping a column value to the row ids that contain it.
///
/// Inner nodes only hold "signposts" (separator keys) that tell a search which
/// child to go down. All real entries live in the leaves, and the leaves are
/// linked left-to-right so range queries (price BETWEEN 10 AND 20) can walk
/// along the bottom of the tree without climbing back up.
///
/// Finding a key costs one node visit per level. With 64 keys per node,
/// 50,000 keys fit in a tree only 3 levels deep.
/// </summary>
public sealed class BPlusTree
{
    public sealed class Node
    {
        public bool IsLeaf;
        public readonly List<object?> Keys = [];
        public readonly List<Node> Children = [];        // inner nodes only
        public readonly List<List<int>> RowIds = [];      // leaves only (one list per key)
        public Node? NextLeaf;                            // leaves only
    }

    private readonly int _maxKeys;

    public BPlusTree(int maxKeysPerNode = 64)
    {
        if (maxKeysPerNode < 3) throw new ArgumentOutOfRangeException(nameof(maxKeysPerNode));
        _maxKeys = maxKeysPerNode;
        Root = new Node { IsLeaf = true };
    }

    public Node Root { get; private set; }
    public int Height { get; private set; } = 1;
    public int KeyCount { get; private set; }

    /// <summary>Nodes touched by the most recent Seek/Range call, root first.</summary>
    public List<Node> LastPath { get; } = [];

    /// <summary>Running total of nodes visited (used for query stats).</summary>
    public long NodeVisits { get; private set; }

    // ---------- insert ----------

    public void Insert(object? key, int rowId)
    {
        var split = InsertInto(Root, key, rowId);
        if (split is { } s)
        {
            var newRoot = new Node { IsLeaf = false };
            newRoot.Keys.Add(s.Separator);
            newRoot.Children.Add(Root);
            newRoot.Children.Add(s.Right);
            Root = newRoot;
            Height++;
        }
    }

    private (object? Separator, Node Right)? InsertInto(Node node, object? key, int rowId)
    {
        if (node.IsLeaf)
        {
            int i = LowerBound(node.Keys, key);
            if (i < node.Keys.Count && Values.Compare(node.Keys[i], key) == 0)
            {
                node.RowIds[i].Add(rowId);
                return null;
            }
            node.Keys.Insert(i, key);
            node.RowIds.Insert(i, [rowId]);
            KeyCount++;
            return node.Keys.Count > _maxKeys ? SplitLeaf(node) : null;
        }

        int child = ChildIndex(node, key);
        var split = InsertInto(node.Children[child], key, rowId);
        if (split is not { } s) return null;
        node.Keys.Insert(child, s.Separator);
        node.Children.Insert(child + 1, s.Right);
        return node.Keys.Count > _maxKeys ? SplitInner(node) : null;
    }

    private static (object?, Node) SplitLeaf(Node leaf)
    {
        int mid = leaf.Keys.Count / 2;
        var right = new Node { IsLeaf = true, NextLeaf = leaf.NextLeaf };
        right.Keys.AddRange(leaf.Keys.GetRange(mid, leaf.Keys.Count - mid));
        right.RowIds.AddRange(leaf.RowIds.GetRange(mid, leaf.RowIds.Count - mid));
        leaf.Keys.RemoveRange(mid, leaf.Keys.Count - mid);
        leaf.RowIds.RemoveRange(mid, leaf.RowIds.Count - mid);
        leaf.NextLeaf = right;
        return (right.Keys[0], right); // a copy of the first right key goes up as a signpost
    }

    private static (object?, Node) SplitInner(Node node)
    {
        int mid = node.Keys.Count / 2;
        object? separator = node.Keys[mid];
        var right = new Node { IsLeaf = false };
        right.Keys.AddRange(node.Keys.GetRange(mid + 1, node.Keys.Count - mid - 1));
        right.Children.AddRange(node.Children.GetRange(mid + 1, node.Children.Count - mid - 1));
        node.Keys.RemoveRange(mid, node.Keys.Count - mid);
        node.Children.RemoveRange(mid + 1, node.Children.Count - mid - 1);
        return (separator, right); // the middle key moves up (it is not kept here)
    }

    // ---------- delete ----------

    /// <summary>
    /// Removes one row id. To keep things simple the key itself stays in the
    /// leaf with an empty list (a "tombstone"); searches skip empty entries.
    /// </summary>
    public void Remove(object? key, int rowId)
    {
        var leaf = FindLeaf(key, track: false);
        int i = LowerBound(leaf.Keys, key);
        if (i < leaf.Keys.Count && Values.Compare(leaf.Keys[i], key) == 0)
            leaf.RowIds[i].Remove(rowId);
    }

    // ---------- search ----------

    public bool ContainsKey(object? key)
    {
        var leaf = FindLeaf(key, track: false);
        int i = LowerBound(leaf.Keys, key);
        return i < leaf.Keys.Count && Values.Compare(leaf.Keys[i], key) == 0 && leaf.RowIds[i].Count > 0;
    }

    /// <summary>Exact-match lookup: WHERE column = value.</summary>
    public IReadOnlyList<int> Seek(object? key)
    {
        LastPath.Clear();
        var leaf = FindLeaf(key, track: true);
        int i = LowerBound(leaf.Keys, key);
        if (i < leaf.Keys.Count && Values.Compare(leaf.Keys[i], key) == 0) return leaf.RowIds[i];
        return [];
    }

    /// <summary>Range lookup. A null bound means "unbounded" on that side.</summary>
    public IEnumerable<int> Range(object? low, bool lowInclusive, object? high, bool highInclusive, bool hasLow, bool hasHigh)
    {
        LastPath.Clear();
        Node? leaf;
        int i;
        if (hasLow)
        {
            leaf = FindLeaf(low, track: true);
            i = LowerBound(leaf.Keys, low);
        }
        else
        {
            leaf = LeftmostLeaf();
            i = 0;
        }

        while (leaf is not null)
        {
            for (; i < leaf.Keys.Count; i++)
            {
                var k = leaf.Keys[i];
                if (k is null) continue; // NULLs never match a range
                if (hasLow)
                {
                    int c = Values.Compare(k, low);
                    if (c < 0 || (c == 0 && !lowInclusive)) continue;
                }
                if (hasHigh)
                {
                    int c = Values.Compare(k, high);
                    if (c > 0 || (c == 0 && !highInclusive)) yield break;
                }
                foreach (var id in leaf.RowIds[i]) yield return id;
            }
            leaf = leaf.NextLeaf;
            if (leaf is not null) { NodeVisits++; i = 0; }
        }
    }

    private Node FindLeaf(object? key, bool track)
    {
        var node = Root;
        while (true)
        {
            if (track) { LastPath.Add(node); NodeVisits++; }
            if (node.IsLeaf) return node;
            node = node.Children[ChildIndex(node, key)];
        }
    }

    private Node LeftmostLeaf()
    {
        var node = Root;
        while (true)
        {
            LastPath.Add(node);
            NodeVisits++;
            if (node.IsLeaf) return node;
            node = node.Children[0];
        }
    }

    /// <summary>Which child to follow: the number of separator keys that are &lt;= key.</summary>
    private static int ChildIndex(Node node, object? key)
    {
        int lo = 0, hi = node.Keys.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (Values.Compare(node.Keys[mid], key) <= 0) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>First position whose key is &gt;= key (binary search).</summary>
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

    /// <summary>Counts every node in the tree (for the UI).</summary>
    public int NodeCount()
    {
        int count = 0;
        var stack = new Stack<Node>();
        stack.Push(Root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            count++;
            foreach (var c in n.Children) stack.Push(c);
        }
        return count;
    }
}
