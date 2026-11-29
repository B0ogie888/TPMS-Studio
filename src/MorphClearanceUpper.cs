using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace TpmsStudio
{
    internal sealed partial class ClearanceGrid
    {
        const byte StartSide = 1;
        const byte EndSide = 2;
        const byte SideMask = StartSide | EndSide;
        const byte InSeparator = 4;

        // To improve the global upper bound, refine only a separator of the two
        // plateau faces. Everything on either side is optimistically joined to its
        // own plateau. A real path must still cross the refined region. This lets
        // a large solid keep its coarse sampling away from the limiting passages.
        internal void RefineUpper(MorphClearanceResult result)
        {
            double certifiedRadius = result.LowerDiameterMm / 2;
            if (certifiedRadius <= delta || result.UpperDiameterMm <= 2 * certifiedRadius + margin)
                return;
            var coarseCells = FindSeparatorCells(certifiedRadius);
            var activeKeys = new List<long>();
            for (int i = 0; i < coarseCells.Length; i++)
                if ((coarseCells[i] & InSeparator) != 0)
                    activeKeys.Add(i);
            if (activeKeys.Count == 0)
            {
                result.UpperDiameterMm = Math.Min(result.UpperDiameterMm, 2 * (certifiedRadius + margin));
                return;
            }

            const int sampleBudget = 640000;
            int samplesUsed = 0;
            for (int factor = 2; factor <= 64; factor *= 2)
            {
                if (activeKeys.Count > (sampleBudget - samplesUsed) / 8)
                    break;
                samplesUsed += 8 * activeKeys.Count;
                var refinedCells = RefineSeparatorCells(activeKeys, factor, certifiedRadius);
                double upperRadius = CrossingRadiusBound(refinedCells, coarseCells, factor, certifiedRadius);
                double upperDiameter = 2 * (upperRadius + margin);
                if (upperDiameter < result.UpperDiameterMm)
                {
                    result.UpperDiameterMm = upperDiameter;
                    result.UpperStepMm = result.StepMm / factor;
                }
                if (upperRadius <= certifiedRadius + margin)
                    break;
                activeKeys.Clear();
                foreach (SeparatorCell cell in refinedCells)
                    activeKeys.Add(cell.Key);
            }
        }

        struct SeparatorCell
        {
            internal long Key;
            internal double RadiusBound;
        }

        // Active roots hold negative sizes. The two reserved roots represent
        // all start and all end contacts, even on disjoint pieces of a plane.
        sealed class PlateauComponents
        {
            readonly int[] links;
            internal readonly int Start, End;

            internal PlateauComponents(int count)
            {
                links = new int[count + 2];
                Start = count;
                End = count + 1;
                Add(Start);
                Add(End);
            }

            internal void Add(int i)
            {
                links[i] = -1;
            }

            internal bool IsActive(int i)
            {
                return links[i] != 0;
            }

            internal int Root(int i)
            {
                int root = i;
                while (links[root] > 0)
                    root = links[root] - 1;
                while (i != root)
                {
                    int next = links[i] - 1;
                    links[i] = root + 1;
                    i = next;
                }
                return root;
            }

            internal bool Join(int firstRoot, int secondRoot)
            {
                firstRoot = Root(firstRoot);
                secondRoot = Root(secondRoot);
                if (firstRoot == secondRoot)
                    return false;
                // A contact between terminal roots reports a crossing while keeping their labels distinct.
                if (firstRoot >= Start && secondRoot >= Start)
                    return true;
                if (secondRoot >= Start || (firstRoot < Start && links[firstRoot] > links[secondRoot]))
                {
                    int swap = firstRoot;
                    firstRoot = secondRoot;
                    secondRoot = swap;
                }
                links[firstRoot] += links[secondRoot];
                links[secondRoot] = firstRoot + 1;
                return false;
            }
        }

        static readonly int[][] SeparatorOffsets = MakeSeparatorOffsets();

        static int[][] MakeSeparatorOffsets()
        {
            var offsets = new List<int[]>();
            for (int z = -1; z <= 1; z++)
                for (int y = -1; y <= 1; y++)
                    for (int x = -1; x <= 1; x++)
                        if (x != 0 || y != 0 || z != 0)
                            offsets.Add(new[] { x, y, z });
            return offsets.ToArray();
        }

        byte[] FindSeparatorCells(double certifiedRadius)
        {
            var order = new List<int>();
            for (int id = 0; id < distance.Length; id++)
                if (distance[id] + delta + margin >= certifiedRadius)
                    order.Add(id);
            order.Sort((a, b) =>
            {
                int rank = distance[b].CompareTo(distance[a]);
                return rank != 0 ? rank : a.CompareTo(b);
            });
            var components = new PlateauComponents(distance.Length);
            int last = n[(int)axis] - 1;
            for (int i = 0; i < order.Count; i++)
            {
                if ((i & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                int id = order[i], axisIndex = IndexOnAxis(id);
                components.Add(id);
                if (axisIndex == 0)
                    components.Join(id, components.Start);
                if (axisIndex == last)
                    components.Join(id, components.End);
                int x = id % row, y = id / row % n[1], z = id / layer;
                foreach (int[] offset in SeparatorOffsets)
                {
                    int neighborX = x + offset[0], neighborY = y + offset[1], neighborZ = z + offset[2];
                    if ((uint)neighborX >= n[0] || (uint)neighborY >= n[1] || (uint)neighborZ >= n[2])
                        continue;
                    int next = neighborX + neighborY * row + neighborZ * layer;
                    if (components.IsActive(next))
                        components.Join(id, next);
                }
            }
            var cells = new byte[distance.Length];
            foreach (int id in order)
            {
                int component = components.Root(id);
                if (component == components.Start)
                    cells[id] = StartSide;
                else if (component == components.End)
                    cells[id] = EndSide;
            }
            var frontier = new List<int>();
            foreach (int id in order)
            {
                if ((cells[id] & SideMask) != StartSide)
                    continue;
                int x = id % row, y = id / row % n[1], z = id / layer;
                foreach (int[] offset in SeparatorOffsets)
                {
                    int neighborX = x + offset[0], neighborY = y + offset[1], neighborZ = z + offset[2];
                    if ((uint)neighborX >= n[0] || (uint)neighborY >= n[1] || (uint)neighborZ >= n[2])
                        continue;
                    int next = neighborX + neighborY * row + neighborZ * layer;
                    if ((cells[next] & SideMask) != EndSide)
                        continue;
                    MarkUpperCell(cells, id, frontier);
                    MarkUpperCell(cells, next, frontier);
                }
            }
            // Give the cut room to move around a curved neck. Marking *both* sides
            // of every class-changing contact includes corner and edge contacts.
            for (int layerIndex = 0; layerIndex < 2; layerIndex++)
            {
                var nextFrontier = new List<int>();
                foreach (int id in frontier)
                {
                    token.ThrowIfCancellationRequested();
                    int x = id % row, y = id / row % n[1], z = id / layer;
                    foreach (int[] offset in SeparatorOffsets)
                    {
                        int neighborX = x + offset[0], neighborY = y + offset[1], neighborZ = z + offset[2];
                        if ((uint)neighborX >= n[0] || (uint)neighborY >= n[1] || (uint)neighborZ >= n[2])
                            continue;
                        int next = neighborX + neighborY * row + neighborZ * layer;
                        if (cells[next] != 0)
                            MarkUpperCell(cells, next, nextFrontier);
                    }
                }
                frontier = nextFrontier;
            }
            return cells;
        }

        static void MarkUpperCell(byte[] cells, int id, List<int> frontier)
        {
            if ((cells[id] & InSeparator) != 0)
                return;
            cells[id] |= InSeparator;
            frontier.Add(id);
        }

        double SubcellCenter(int dimension, int fineIndex, int factor, out double size)
        {
            int coarseIndex = fineIndex / factor;
            double left = coarseIndex == 0
                              ? lo[dimension]
                              : .5 * (position[dimension][coarseIndex - 1] + position[dimension][coarseIndex]);
            double right = coarseIndex == n[dimension] - 1
                               ? hi[dimension]
                               : .5 * (position[dimension][coarseIndex] + position[dimension][coarseIndex + 1]);
            size = (right - left) / factor;
            return left + (fineIndex % factor + .5) * size;
        }

        List<SeparatorCell> RefineSeparatorCells(List<long> activeKeys, int factor, double certifiedRadius)
        {
            int width = n[0] * factor, height = n[1] * factor, parentWidth = width / 2;
            long planeStride = (long)width * height;
            var children = new SeparatorCell[activeKeys.Count * 8];
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 };
            Parallel.For(
                0, activeKeys.Count, options,
                i =>
                {
                    long key = activeKeys[i];
                    int firstX = 2 * (int)(key % parentWidth);
                    int firstY = 2 * (int)(key / parentWidth % (height / 2));
                    int firstZ = 2 * (int)(key / (planeStride / 4));
                    for (int octant = 0; octant < 8; octant++)
                    {
                        int childX = firstX + (octant & 1);
                        int childY = firstY + ((octant >> 1) & 1);
                        int childZ = firstZ + (octant >> 2);
                        double sizeX, sizeY, sizeZ;
                        var center = new V3(SubcellCenter(0, childX, factor, out sizeX),
                                            SubcellCenter(1, childY, factor, out sizeY),
                                            SubcellCenter(2, childZ, factor, out sizeZ));
                        // Unsigned distances may include exterior voxels. Including
                        // those can only increase the allowable radius in this graph.
                        children[8 * i + octant] = new SeparatorCell
                        {
                            Key = childX + (long)width * childY + planeStride * childZ,
                            RadiusBound = solid.UnsignedDistance(center) +
                                          .5 * Math.Sqrt(sizeX * sizeX + sizeY * sizeY + sizeZ * sizeZ) + margin
                        };
                    }
                });
            var refinedCells = new List<SeparatorCell>();
            foreach (var child in children)
                if (child.RadiusBound >= certifiedRadius)
                    refinedCells.Add(child);
            return refinedCells;
        }

        double CrossingRadiusBound(List<SeparatorCell> refinedCells, byte[] coarseCells, int factor,
                                   double certifiedRadius)
        {
            refinedCells.Sort((a, b) => b.RadiusBound.CompareTo(a.RadiusBound));
            var components = new PlateauComponents(refinedCells.Count);
            var activeIndices = new Dictionary<long, int>(refinedCells.Count, EdgeKeyComparer.Instance);
            int width = n[0] * factor, height = n[1] * factor, depth = n[2] * factor;
            long planeStride = (long)width * height;
            int last = n[(int)axis] * factor - 1;
            for (int i = 0; i < refinedCells.Count; i++)
            {
                if ((i & 1023) == 0)
                    token.ThrowIfCancellationRequested();
                long key = refinedCells[i].Key;
                int x = (int)(key % width), y = (int)(key / width % height), z = (int)(key / planeStride);
                int axisIndex = axis == GradingAxis.X ? x : axis == GradingAxis.Y ? y : z;
                components.Add(i);
                activeIndices.Add(key, i);
                if (axisIndex == 0)
                    components.Join(i, components.Start);
                if (axisIndex == last)
                    components.Join(i, components.End);
                foreach (int[] offset in SeparatorOffsets)
                {
                    int neighborX = x + offset[0], neighborY = y + offset[1], neighborZ = z + offset[2];
                    if ((uint)neighborX >= width || (uint)neighborY >= height || (uint)neighborZ >= depth)
                        continue;
                    int side =
                        coarseCells[neighborX / factor + row * (neighborY / factor) + layer * (neighborZ / factor)];
                    int neighbor;
                    if (side == StartSide)
                        neighbor = components.Start;
                    else if (side == EndSide)
                        neighbor = components.End;
                    else if (side == 0 ||
                             !activeIndices.TryGetValue(neighborX + (long)width * neighborY + planeStride * neighborZ,
                                                        out neighbor))
                        continue;
                    if (components.Join(i, neighbor))
                        return refinedCells[i].RadiusBound;
                }
            }
            return certifiedRadius;
        }
    }
}
