using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace TpmsStudio
{
    internal sealed partial class ClearanceGrid
    {
        internal void ProbeDiameter(double diameter, MorphClearanceResult result)
        {
            var probe = new AdaptiveProbe(this, diameter);
            probe.Run(result);
        }

        // Closed boxes tile the whole slab. A sphere centre can occur only in a
        // box whose centre clearance plus its half diagonal reaches the radius.
        // Splitting the current separator is just a work-order heuristic: neither
        // side is contracted or discarded, so alternative routes remain eligible.
        sealed partial class AdaptiveProbe
        {
            // Shared limits apply to every model. A budget exit preserves all
            // previous certificates and leaves an undecided target unresolved.
            const int MaxTreeCells = 1400000;
            const int MaxContacts = 3200000;
            const int MaxLevel = 13;
            readonly ClearanceGrid grid;
            readonly double diameter, radius;
            readonly int[] roots;
            Cell[] tree = new Cell[16384];
            int count = 1;
            double finestStep;

            struct Cell
            {
                internal int X, Y, Z, Level;
                // 0 = active leaf, -1 = excluded, positive = first of eight children.
                internal int Children, Id;
                internal double Distance, Pad;
                internal double Bound { get { return Distance + Pad; } }
            }

            internal AdaptiveProbe(ClearanceGrid grid, double diameter)
            {
                this.grid = grid;
                this.diameter = diameter;
                radius = diameter / 2;
                roots = new int[grid.distance.Length];
                finestStep = Math.Max(grid.spacing[0], Math.Max(grid.spacing[1], grid.spacing[2]));
            }

            internal void Run(MorphClearanceResult result)
            {
                if (!CreateRoots()) { result.BudgetLimited = true; return; }
                V3[] fallbackRoute = null;
                double fallbackStep = finestStep;
                // Polishing a whole route costs more than refining an early cut.
                // Leave progressively more graph passes between polishing attempts.
                int nextWitness = 9, witnessInterval = 5;
                for (int iteration = 0; iteration < 50; iteration++)
                {
                    grid.token.ThrowIfCancellationRequested();
                    var graph = BuildGraph();
                    if (graph == null) break;
                    int crossing;
                    bool[] selected = Separator(graph, out crossing);
                    if (crossing < 0)
                    {
                        result.ExcludeAt(diameter);
                        result.UpperStepMm = finestStep;
                        return;
                    }
                    if (grid.poreSpace != null)
                    {
                        // The optimistic graph can only disprove a pore passage. A
                        // fully feasible crossing or an exhausted budget cannot do so.
                        Cell contact = tree[graph.Leaves[crossing]];
                        if (contact.Distance - contact.Pad >= radius || !SplitSelected(graph, selected)) return;
                        continue;
                    }

                    // A cut can be refined long before a full trial route is useful.
                    // Also resolve the necks along the current witness, including
                    // alternate approaches on either side of the separator.
                    bool triedWitness = false;
                    if (iteration >= 6 || graph.Neighbors.Length > MaxContacts)
                    {
                        int[] path = CandidatePath(graph);
                        fallbackRoute = Array.ConvertAll(path, i => Center(tree[graph.Leaves[i]]));
                        fallbackStep = finestStep;
                        foreach (int i in path)
                        {
                            RefineRouteCell(graph, selected, i);
                            for (int k = graph.Offsets[i]; k < graph.Offsets[i + 1]; k++)
                                RefineRouteCell(graph, selected, graph.Neighbors[k]);
                        }
                        if (iteration == nextWitness)
                        {
                            nextWitness += witnessInterval++;
                            triedWitness = true;
                            if (TryWitness(fallbackRoute, fallbackStep, result)) return;
                            fallbackRoute = null;
                        }
                    }
                    if (!SplitSelected(graph, selected))
                    {
                        // For a loose target both terminal regions may already
                        // meet in fully certified cells, with nothing left to split.
                        if (!triedWitness && fallbackRoute == null)
                        {
                            fallbackRoute = Array.ConvertAll(CandidatePath(graph), i => Center(tree[graph.Leaves[i]]));
                            fallbackStep = finestStep;
                        }
                        break;
                    }
                }
                // The last affordable graph can still provide a real witness
                // even when its next level would exceed the contact budget.
                if (fallbackRoute != null && TryWitness(fallbackRoute, fallbackStep, result)) return;
                result.BudgetLimited = true;
            }

            bool TryWitness(V3[] route, double step, MorphClearanceResult result)
            {
                if (route.Length != 0)
                    grid.RefinePathFromChain(route, step, diameter, result);
                return result.LowerDiameterMm >= diameter;
            }

            void RefineRouteCell(ContactGraph graph, bool[] selected, int index)
            {
                Cell c = tree[graph.Leaves[index]];
                if (c.Level < 6 && c.Distance - c.Pad < radius) selected[index] = true;
            }

            bool Reserve(int needed)
            {
                if (needed > MaxTreeCells) return false;
                if (needed > tree.Length) Array.Resize(ref tree, Math.Min(MaxTreeCells, Math.Max(tree.Length * 2, needed)));
                return true;
            }

            bool CreateRoots()
            {
                for (int id = 0; id < roots.Length; ++id)
                {
                    if ((id & 8191) == 0) grid.token.ThrowIfCancellationRequested();
                    double d = grid.distance[id], pad = grid.delta + grid.margin;
                    if (d + pad < radius) continue;
                    if (!Reserve(count + 1)) return false;
                    roots[id] = count;
                    tree[count++] = new Cell { X = id % grid.row, Y = id / grid.row % grid.n[1],
                        Z = id / grid.layer, Distance = d, Pad = pad };
                }
                return true;
            }

            V3 Center(Cell c, out double halfDiagonal)
            {
                int factor = 1 << c.Level;
                double sx, sy, sz;
                V3 point = new V3(grid.SubcellCenter(0, c.X, factor, out sx),
                                  grid.SubcellCenter(1, c.Y, factor, out sy),
                                  grid.SubcellCenter(2, c.Z, factor, out sz));
                halfDiagonal = .5 * Math.Sqrt(sx * sx + sy * sy + sz * sz);
                return point;
            }

            V3 Center(Cell c)
            {
                if (c.Level == 0) return new V3(grid.position[0][c.X], grid.position[1][c.Y], grid.position[2][c.Z]);
                double ignored;
                return Center(c, out ignored);
            }

            int PlaneSide(Cell c)
            {
                int d = (int)grid.axis;
                int i = d == 0 ? c.X : d == 1 ? c.Y : c.Z;
                return i == 0 ? 1 : i == ((long)grid.n[d] << c.Level) - 1 ? 2 : 0;
            }

            bool SplitSelected(ContactGraph graph, bool[] selected)
            {
                var split = new List<int>();
                int deepest = 0;
                for (int i = 0; i < selected.Length; ++i)
                {
                    if (!selected[i]) continue;
                    int index = graph.Leaves[i];
                    Cell cell = tree[index];
                    if (cell.Distance - cell.Pad >= radius || cell.Level >= MaxLevel) continue;
                    int level = cell.Level + 1;
                    if ((long)Math.Max(grid.n[0], Math.Max(grid.n[1], grid.n[2])) << level > int.MaxValue) continue;
                    split.Add(index);
                    deepest = Math.Max(deepest, level);
                }
                if (split.Count == 0 || !Reserve(count + 8 * split.Count)) return false;
                var options = new ParallelOptions { CancellationToken = grid.token, MaxDegreeOfParallelism = 4 };
                int begin = count;
                Parallel.For(0, split.Count, options, i =>
                {
                    int index = split[i], first = begin + 8 * i;
                    Cell old = tree[index];
                    for (int octant = 0; octant < 8; ++octant)
                    {
                        Cell child = new Cell { X = 2 * old.X + (octant & 1), Y = 2 * old.Y + ((octant >> 1) & 1),
                                               Z = 2 * old.Z + (octant >> 2), Level = old.Level + 1 };
                        double half;
                        V3 point = Center(child, out half);
                        child.Pad = half + grid.margin;
                        // For an outside centre the unsigned value is optimistic.
                        // Keep its sign when the parent cannot certify the centre is inside.
                        if (grid.poreSpace != null) child.Distance = grid.poreSpace.Clearance(point);
                        else
                        {
                            child.Distance = grid.solid.UnsignedDistance(point);
                            if (old.Distance <= old.Pad && !grid.solid.Contains(point)) child.Distance = 0;
                        }
                        if (child.Bound < radius) child.Children = -1;
                        tree[first + octant] = child;
                    }
                    tree[index].Children = first;
                });
                count += 8 * split.Count;
                double baseStep = Math.Max(grid.spacing[0], Math.Max(grid.spacing[1], grid.spacing[2]));
                finestStep = Math.Min(finestStep, baseStep / (1 << deepest));
                return true;
            }

            // At the finer leaf's resolution, the adjacent box either identifies
            // the neighbor itself or an ancestor containing it. Finer neighbors
            // are enumerated by the reciprocal visit. This includes edge/point contacts.
            int Neighbor(Cell c, int dx, int dy, int dz)
            {
                int x = c.X + dx, y = c.Y + dy, z = c.Z + dz, level = c.Level;
                int bx = x >> level, by = y >> level, bz = z >> level;
                if ((uint)bx >= grid.n[0] || (uint)by >= grid.n[1] || (uint)bz >= grid.n[2]) return -1;
                int node = roots[bx + by * grid.row + bz * grid.layer];
                if (node == 0) return -1;
                int child;
                while ((child = tree[node].Children) > 0 && level > 0)
                {
                    level--;
                    node = child + ((x >> level) & 1) + 2 * ((y >> level) & 1) + 4 * ((z >> level) & 1);
                }
                return tree[node].Children == 0 ? node : -1;
            }
        }
    }
}
