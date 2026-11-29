using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal sealed partial class ClearanceGrid
    {
        // Dense arrays (clearance, best capacity, heap position and predecessor) consume
        // at most 96 MiB at this limit, in addition to the mesh and its validation BVH.
        const int MaxNodes = 3500000;
        readonly SolidDomain solid;
        readonly GradingAxis axis;
        readonly CancellationToken token;
        readonly double[] lo, hi, spacing = new double[3];
        readonly double[][] position = new double [3][];
        readonly int[] n = new int[3];
        readonly int row, layer;
        readonly double[] distance;
        readonly double margin, delta;
        readonly bool limited;

        internal ClearanceGrid(SolidDomain solid, GradingAxis axis, double from, double to, double requested,
                               CancellationToken token)
            : this(solid.Minimum, solid.Maximum, axis, from, to, requested, token)
        {
            this.solid = solid;
        }

        ClearanceGrid(V3 a, V3 b, GradingAxis axis, double from, double to, double requested, CancellationToken token)
        {
            this.axis = axis;
            this.token = token;
            lo = new[] { a.X, a.Y, a.Z };
            hi = new[] { b.X, b.Y, b.Z };
            lo[(int)axis] = from;
            hi[(int)axis] = to;
            double step = requested;
            if (NodeCount(step) > MaxNodes)
            {
                limited = true;
                double small = 0, large = Math.Max(hi[0] - lo[0], Math.Max(hi[1] - lo[1], hi[2] - lo[2]));
                for (int i = 0; i < 56; i++)
                {
                    double mid = (small + large) / 2;
                    if (NodeCount(mid) > MaxNodes)
                        small = mid;
                    else
                        large = mid;
                }
                step = large;
            }
            double square = 0;
            for (int d = 0; d < 3; d++)
            {
                n[d] = Math.Max(3, 1 + (int)Math.Ceiling((hi[d] - lo[d]) / step));
                spacing[d] = (hi[d] - lo[d]) / (n[d] - 1);
                position[d] = new double[n[d]];
                for (int i = 0; i < n[d]; i++)
                    position[d][i] = i == n[d] - 1 ? hi[d] : lo[d] + i * spacing[d];
                square += spacing[d] * spacing[d];
            }
            delta = .5 * Math.Sqrt(square);
            row = n[0];
            layer = row * n[1];
            distance = new double[layer * n[2]];
            double scale = Math.Max(
                1, Math.Max(Math.Max(Math.Abs(a.X), Math.Abs(b.X)),
                            Math.Max(Math.Max(Math.Abs(a.Y), Math.Abs(b.Y)), Math.Max(Math.Abs(a.Z), Math.Abs(b.Z)))));
            margin = 1e-10 * scale;
        }

        long NodeCount(double step)
        {
            long size = 1;
            for (int d = 0; d < 3; d++)
            {
                double count = Math.Max(3, 1 + Math.Ceiling((hi[d] - lo[d]) / step));
                if (count > MaxNodes / size)
                    return MaxNodes + 1;
                size *= (int)count;
            }
            return size;
        }

        internal double GridStepMm { get { return Math.Max(spacing[0], Math.Max(spacing[1], spacing[2])); } }

        internal void Sample()
        {
            var hits = new List<double>();
            for (int z = 0; z < n[2]; z++)
                for (int y = 0; y < n[1]; y++)
                {
                    token.ThrowIfCancellationRequested();
                    double py = position[1][y], pz = position[2][z];
                    solid.ClearanceRow(py, pz, hits);
                    int crossing = 0;
                    for (int x = 0; x < n[0]; x++)
                    {
                        double px = position[0][x];
                        while (crossing < hits.Count && hits[crossing] <= px)
                            crossing++;
                        if ((crossing & 1) != 0)
                            distance[z * layer + y * row + x] = solid.UnsignedDistance(new V3(px, py, pz));
                    }
                }
        }

        V3 Point(int id)
        {
            return new V3(position[0][id % row], position[1][(id / row) % n[1]], position[2][id / layer]);
        }

        int IndexOnAxis(int id)
        {
            return axis == GradingAxis.X ? id % row : axis == GradingAxis.Y ? (id / row) % n[1] : id / layer;
        }

        internal void Run(MorphClearanceResult result)
        {
            Sample();
            result.StepMm = GridStepMm;
            result.UpperStepMm = result.StepMm;
            result.BudgetLimited = limited;
            double capacity;
            var route = Search(0, out capacity);
            // Every centre path meets a 26-connected chain of closed Voronoi cells.
            // Inside a cell, positive signed clearance rises by at most its half diagonal
            // from the sample. Exterior samples set to zero only enlarge this upper bound.
            V3 a = solid.Minimum, b = solid.Maximum;
            result.UpperDiameterMm = Math.Min(2 * (capacity + delta + margin),
                                              Math.Min(b.X - a.X, Math.Min(b.Y - a.Y, b.Z - a.Z)) + 2 * margin);
            var witness = new ClearanceWitness(solid, axis, result.FromMm, result.ToMm, result.StepMm, margin, token);
            if (route.Length > 0)
            {
                witness.TryRoute(route, result);
                double ignored;
                var guarded = Search(.5, out ignored);
                if (guarded.Length > 0)
                    witness.TryRoute(guarded, result);
                witness.RefineWitness(result);
            }
            if (limited && result.UpperDiameterMm > result.LowerDiameterMm)
                RefineUpper(result);
        }

        // Multi-source widest path. Penalty zero supplies the optimistic graph bound.
        // A half-edge penalty favours a physically better-resolved witness candidate.
        V3[] Search(double penalty, out double capacity)
        {
            var best = new double[distance.Length];
            var previous = new int[distance.Length];
            var heap = new MaxHeap(best);
            int last = n[(int)axis] - 1;
            for (int i = 0; i < distance.Length; i++)
                if (distance[i] > 0 && IndexOnAxis(i) == 0)
                {
                    best[i] = distance[i];
                    previous[i] = -1;
                    heap.Raise(i);
                }
            int visited = 0;
            while (heap.Count != 0)
            {
                if ((visited++ & 2047) == 0)
                    token.ThrowIfCancellationRequested();
                int at = heap.Pop();
                if (IndexOnAxis(at) == last)
                {
                    capacity = best[at];
                    var path = new List<V3>();
                    for (int i = at; i != -1; i = previous[i])
                        path.Add(Point(i));
                    path.Reverse();
                    return path.ToArray();
                }
                int x = at % row, y = (at / row) % n[1], z = at / layer;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if ((uint)(x + dx) >= n[0] || (uint)(y + dy) >= n[1] || (uint)(z + dz) >= n[2])
                                continue;
                            int next = at + dx + row * dy + layer * dz;
                            if (next == at || distance[next] <= 0 || best[next] >= best[at])
                                continue;
                            double bound = Math.Min(distance[next], best[at]);
                            if (penalty != 0)
                            {
                                double ex = dx * spacing[0], ey = dy * spacing[1], ez = dz * spacing[2];
                                bound = Math.Min(bound, .5 * (distance[at] + distance[next]) -
                                                            penalty * Math.Sqrt(ex * ex + ey * ey + ez * ez));
                            }
                            if (bound <= best[next])
                                continue;
                            best[next] = bound;
                            previous[next] = at;
                            heap.Raise(next);
                        }
            }
            capacity = 0;
            return new V3[0];
        }

        internal sealed class MaxHeap
        {
            readonly List<int> ids = new List<int>();
            readonly int[] positions;
            readonly double[] keys;
            internal MaxHeap(double[] keys)
            {
                this.keys = keys;
                positions = new int[keys.Length];
            }
            internal int Count
            {
                get {
                    return ids.Count;
                }
            }
            internal void Raise(int id)
            {
                int i = positions[id] - 1;
                if (i < 0)
                {
                    i = ids.Count;
                    ids.Add(id);
                }
                while (i > 0)
                {
                    int p = (i - 1) / 2, old = ids[p];
                    if (keys[old] >= keys[id])
                        break;
                    ids[i] = old;
                    positions[old] = i + 1;
                    i = p;
                }
                ids[i] = id;
                positions[id] = i + 1;
            }
            internal int Pop()
            {
                int first = ids[0], last = ids[ids.Count - 1];
                ids.RemoveAt(ids.Count - 1);
                positions[first] = 0;
                if (ids.Count == 0)
                    return first;
                int i = 0;
                while (2 * i + 1 < ids.Count)
                {
                    int c = 2 * i + 1;
                    if (c + 1 < ids.Count && keys[ids[c + 1]] > keys[ids[c]])
                        c++;
                    if (keys[ids[c]] <= keys[last])
                        break;
                    ids[i] = ids[c];
                    positions[ids[i]] = i + 1;
                    i = c;
                }
                ids[i] = last;
                positions[last] = i + 1;
                return first;
            }
        }
    }
}
