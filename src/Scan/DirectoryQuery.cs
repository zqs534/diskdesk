using System;
using System.Collections.Generic;
using System.Threading;

namespace DiskDesk
{
    internal enum DirectoryOrder { Largest, Smallest, Name, Files }

    internal static class DirectoryQuery
    {
        internal static IReadOnlyList<DirectoryNode> Run(DirectoryNode root, string keyword, long minimum,
            DirectoryOrder order, bool descendants, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string term = (keyword ?? "").Trim().Replace('/', '\\');
            bool recursive = descendants && term.Length != 0;
            bool matchPath = term.IndexOf('\\') >= 0;
            if (!recursive && term.Length == 0 && minimum <= 0 && order == DirectoryOrder.Largest)
                return root.Children;

            var result = new List<DirectoryNode>();
            var pending = new Stack<DirectoryNode>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                var children = pending.Pop().Children;
                for (int i = 0; i < children.Count; i++)
                {
                    if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                    var child = children[i];
                    if (child.TotalBytes < minimum)
                    {
                        // A smaller subtree cannot contain a matching descendant.
                        continue;
                    }
                    if (recursive && child.Children.Count != 0) pending.Push(child);
                    string value = matchPath ? child.Path : child.Name;
                    if (term.Length == 0 || (value ?? "").IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0)
                        result.Add(child);
                }
            }
            if (recursive || order != DirectoryOrder.Largest)
            {
                int comparisons = 0;
                try
                {
                    result.Sort((a, b) =>
                    {
                        if ((++comparisons & 4095) == 0) token.ThrowIfCancellationRequested();
                        int c = order == DirectoryOrder.Name ? 0 : order == DirectoryOrder.Files
                            ? b.TotalFileCount.CompareTo(a.TotalFileCount) : order == DirectoryOrder.Smallest
                            ? a.TotalBytes.CompareTo(b.TotalBytes) : b.TotalBytes.CompareTo(a.TotalBytes);
                        return c != 0 ? c : CompareName(a, b);
                    });
                }
                catch (InvalidOperationException)
                {
                    // Framework List.Sort wraps exceptions raised by the comparer.
                    token.ThrowIfCancellationRequested();
                    throw;
                }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }

        internal struct RankedNode : IComparable<RankedNode>
        {
            internal DirectoryNode Node;
            internal int Depth;
            internal long Index;

            public int CompareTo(RankedNode other)
            {
                int c = other.Node.TotalBytes.CompareTo(Node.TotalBytes);
                if (c != 0) return c;
                c = String.Compare(Node.Path, other.Node.Path, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : Index.CompareTo(other.Index);
            }
        }

        // One cursor per level and at most limit ranked nodes, independent of sibling count.
        internal static IEnumerable<RankedNode> Top(DirectoryNode root, long minimum, int maxDepth, int limit)
        {
            var best = new SortedSet<RankedNode>();
            if (root == null || limit <= 0 || maxDepth <= 0) return best;
            var cursors = new Stack<KeyValuePair<DirectoryNode, int>>();
            cursors.Push(new KeyValuePair<DirectoryNode, int>(root, 0));
            long ordinal = 0;
            while (cursors.Count != 0)
            {
                var cursor = cursors.Pop();
                var siblings = cursor.Key.Children;
                int depth = cursors.Count + 1;
                for (int i = cursor.Value; i < siblings.Count; i++)
                {
                    var node = siblings[i];
                    if (node.TotalBytes >= minimum)
                    {
                        var candidate = new RankedNode { Node = node, Depth = depth, Index = ordinal++ };
                        if (best.Count < limit) best.Add(candidate);
                        else
                        {
                            var worst = best.Max;
                            if (candidate.CompareTo(worst) < 0)
                            {
                                best.Remove(worst);
                                best.Add(candidate);
                            }
                        }
                    }
                    if (depth == maxDepth || node.Children.Count == 0) continue;
                    cursors.Push(new KeyValuePair<DirectoryNode, int>(cursor.Key, i + 1));
                    cursors.Push(new KeyValuePair<DirectoryNode, int>(node, 0));
                    break;
                }
            }
            return best;
        }

        internal static int CompareName(DirectoryNode a, DirectoryNode b)
        {
            int c = String.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : String.CompareOrdinal(a.Path, b.Path);
        }
    }
}
