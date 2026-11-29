using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    internal sealed partial class ClearanceGrid
    {
        sealed partial class AdaptiveProbe
        {
            sealed class ContactGraph
            {
                internal int[] Leaves, Offsets, Neighbors;
                internal byte[] Ends;
            }

            struct Link
            {
                internal int A, B;
            }

            ContactGraph BuildGraph()
            {
                int active = 0;
                for (int i = 1; i < count; ++i)
                    if (tree[i].Children == 0) active++;
                var graph = new ContactGraph
                {
                    Leaves = new int[active], Ends = new byte[active], Offsets = new int[active + 1]
                };
                for (int i = 1, j = 0; i < count; ++i)
                {
                    if (tree[i].Children != 0) continue;
                    graph.Leaves[j] = i;
                    tree[i].Id = j;
                    graph.Ends[j++] = (byte)PlaneSide(tree[i]);
                }
                var links = new List<Link>(Math.Min(MaxContacts, active * 7));
                int[] local = new int[26];
                for (int i = 0; i < active; ++i)
                {
                    if ((i & 1023) == 0) grid.token.ThrowIfCancellationRequested();
                    Cell c = tree[graph.Leaves[i]];
                    int used = 0;
                    for (int z = -1; z <= 1; ++z)
                        for (int y = -1; y <= 1; ++y)
                            for (int x = -1; x <= 1; ++x)
                            {
                                if ((x | y | z) == 0) continue;
                                int node = Neighbor(c, x, y, z);
                                if (node < 0) continue;
                                Cell other = tree[node];
                                int j = other.Id;
                                if (other.Level == c.Level && j >= i) continue;
                                if (other.Level < c.Level && Array.IndexOf(local, j, 0, used) >= 0) continue;
                                local[used++] = j;
                                if (links.Count == MaxContacts) return null;
                                links.Add(new Link { A = i, B = j });
                                graph.Offsets[i + 1]++;
                                graph.Offsets[j + 1]++;
                            }
                }
                int[] cursors = new int[active];
                for (int i = 0; i < active; ++i)
                {
                    cursors[i] = graph.Offsets[i];
                    graph.Offsets[i + 1] += graph.Offsets[i];
                }
                graph.Neighbors = new int[2 * links.Count];
                for (int k = 0; k < links.Count; k++)
                {
                    if ((k & 8191) == 0) grid.token.ThrowIfCancellationRequested();
                    Link link = links[k];
                    graph.Neighbors[cursors[link.A]++] = link.B;
                    graph.Neighbors[cursors[link.B]++] = link.A;
                }
                return graph;
            }

            int[] Ordered(ContactGraph graph, bool optimistic)
            {
                var indices = new int[graph.Leaves.Length];
                var scores = new double[indices.Length];
                for (int i = 0; i < indices.Length; ++i)
                {
                    indices[i] = i;
                    Cell c = tree[graph.Leaves[i]];
                    scores[i] = optimistic ? (c.Distance - c.Pad >= radius ? double.MaxValue : c.Bound) : c.Distance;
                }
                Array.Sort(indices, (a, b) => { int cmp = scores[b].CompareTo(scores[a]); return cmp != 0 ? cmp : a.CompareTo(b); });
                return indices;
            }

            bool[] Separator(ContactGraph graph, out int crossing)
            {
                int[] order = Ordered(graph, true);
                var groups = new PlateauComponents(order.Length);
                crossing = -1;
                foreach (int i in order)
                {
                    if ((i & 1023) == 0) grid.token.ThrowIfCancellationRequested();
                    groups.Add(i);
                    if (graph.Ends[i] == 1) groups.Join(i, groups.Start);
                    if (graph.Ends[i] == 2) groups.Join(i, groups.End);
                    for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; ++k)
                    {
                        int j = graph.Neighbors[k];
                        if (groups.IsActive(j) && groups.Join(i, j) && crossing < 0) crossing = i;
                    }
                }
                if (crossing < 0) return null;
                byte[] side = new byte[order.Length];
                for (int i = 0; i < order.Length; ++i)
                {
                    int root = groups.Root(i);
                    side[i] = (byte)(root == groups.Start ? 1 : root == groups.End ? 2 : 0);
                }
                var selected = new bool[order.Length];
                var border = new List<int>();
                for (int i = 0; i < order.Length; ++i)
                {
                    if (side[i] != 1) continue;
                    for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; ++k)
                    {
                        int j = graph.Neighbors[k];
                        if (side[j] == 2)
                        {
                            if (!selected[i]) { selected[i] = true; border.Add(i); }
                            if (!selected[j]) { selected[j] = true; border.Add(j); }
                        }
                    }
                }
                foreach (int i in border)
                    for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; ++k) selected[graph.Neighbors[k]] = true;
                return selected;
            }

            // Choose a path with the largest minimum measured clearance at cell
            // centres. None of its edges is trusted without the separate STL witness.
            int[] CandidatePath(ContactGraph graph)
            {
                int[] order = Ordered(graph, false);
                var groups = new PlateauComponents(order.Length);
                double cutoff = 0;
                foreach (int i in order)
                {
                    if ((i & 1023) == 0) grid.token.ThrowIfCancellationRequested();
                    groups.Add(i);
                    if (graph.Ends[i] == 1) groups.Join(i, groups.Start);
                    if (graph.Ends[i] == 2) groups.Join(i, groups.End);
                    bool crosses = false;
                    for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; ++k)
                    {
                        int j = graph.Neighbors[k];
                        if (groups.IsActive(j) && groups.Join(i, j)) { crosses = true; break; }
                    }
                    if (crosses) { cutoff = tree[graph.Leaves[i]].Distance; break; }
                }
                int[] previous = new int[order.Length], queue = new int[order.Length];
                int head = 0, tail = 0;
                for (int i = 0; i < order.Length; ++i)
                    if (graph.Ends[i] == 1 && tree[graph.Leaves[i]].Distance >= cutoff)
                    {
                        queue[tail++] = i;
                        previous[i] = -1;
                    }
                while (head < tail)
                {
                    if ((head & 1023) == 0) grid.token.ThrowIfCancellationRequested();
                    int i = queue[head++];
                    if (graph.Ends[i] == 2)
                    {
                        var points = new List<int>();
                        for (int j = i; j >= 0; j = previous[j] - 1) points.Add(j);
                        points.Reverse();
                        return points.ToArray();
                    }
                    for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; ++k)
                    {
                        int j = graph.Neighbors[k];
                        if (previous[j] != 0 || tree[graph.Leaves[j]].Distance < cutoff) continue;
                        previous[j] = i + 1;
                        queue[tail++] = j;
                    }
                }
                return new int[0];
            }
        }
    }
}
