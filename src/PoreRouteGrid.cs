using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TpmsStudio
{
    internal sealed class PoreRouteGrid
    {
        // Per-node storage: clearance, path capacity, predecessor and heap bookkeeping.
        const int MaxNodes = 1500000;
        readonly PoreSpace space;
        readonly PorePort inlet, outlet;
        readonly CancellationToken token;
        readonly double[][] knots = new double [3][], positions = new double [3][];
        readonly int[] n = new int[3];
        readonly double[] values;
        readonly int row, layer;
        readonly double step, cellRadius;
        readonly int firstAxis, lastAxis;
        readonly bool betweenParallelCuts;

        internal PoreRouteGrid(PoreSpace space, PorePort inlet, PorePort outlet, double requested,
                               CancellationToken token)
        {
            this.space = space;
            this.inlet = inlet;
            this.outlet = outlet;
            this.token = token;
            firstAxis = (int)inlet.Axis;
            lastAxis = (int)outlet.Axis;
            betweenParallelCuts = firstAxis == lastAxis && inlet.PositionMm != outlet.PositionMm;
            for (int d = 0; d < 3; d++)
            {
                double lo = PoreSpace.Coord(space.Minimum, d), hi = PoreSpace.Coord(space.Maximum, d);
                if (betweenParallelCuts && d == firstAxis)
                {
                    lo = Math.Min(inlet.PositionMm, outlet.PositionMm);
                    hi = Math.Max(inlet.PositionMm, outlet.PositionMm);
                }
                var marks = new SortedSet<double> { lo, hi };
                foreach (var port in new[] { inlet, outlet })
                {
                    if (d == (int)port.Axis)
                        marks.Add(port.PositionMm);
                    else if (!double.IsInfinity(port.RadiusMm))
                    {
                        double center = PoreSpace.Coord(port.Center, d);
                        if (center > lo && center < hi) marks.Add(center);
                    }
                }
                knots[d] = new List<double>(marks).ToArray();
            }
            double spacing = requested;
            // A bounded grid must cover the entire search volume for the upper proof.
            while (CountNodes(spacing) > MaxNodes)
                spacing *= 1.12;
            double sum = 0, largest = 0;
            for (int d = 0; d < 3; d++)
            {
                var points = new List<double> { knots[d][0] };
                double maximum = 0;
                for (int j = 1; j < knots[d].Length; j++)
                {
                    double lo = knots[d][j - 1], hi = knots[d][j];
                    int intervals = Math.Max(1, (int)Math.Ceiling((hi - lo) / spacing));
                    for (int i = 1; i <= intervals; i++)
                    {
                        double p = i == intervals ? hi : lo + (hi - lo) * i / intervals;
                        if (p <= points[points.Count - 1]) continue;
                        maximum = Math.Max(maximum, p - points[points.Count - 1]);
                        points.Add(p);
                    }
                }
                positions[d] = points.ToArray();
                n[d] = points.Count;
                sum += maximum * maximum;
                largest = Math.Max(largest, maximum);
            }
            step = largest;
            cellRadius = Math.Sqrt(sum) * .5;
            row = n[0];
            layer = row * n[1];
            values = new double[layer * n[2]];
        }

        long CountNodes(double h)
        {
            long count = 1;
            foreach (var marks in knots)
            {
                double axis = 1;
                for (int i = 1; i < marks.Length; i++)
                    axis += Math.Max(1, Math.Ceiling((marks[i] - marks[i - 1]) / h));
                if (axis > MaxNodes / count) return MaxNodes + 1;
                count *= (int)axis;
            }
            return count;
        }

        void Sample()
        {
            var options = new ParallelOptions { CancellationToken = token,
                                                MaxDegreeOfParallelism =
                                                    Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1)) };
            Parallel.For(0, n[2], options,
                         z =>
                         {
                             var hostHits = new List<double>();
                             var wallHits = new List<double>();
                             for (int y = 0; y < n[1]; y++)
                             {
                                 token.ThrowIfCancellationRequested();
                                 space.SampleRow(positions[0], positions[1][y], positions[2][z], values,
                                                 z * layer + y * row, hostHits, wallHits);
                             }
                         });
        }

        V3 Point(int id)
        {
            return new V3(positions[0][id % row], positions[1][id / row % n[1]], positions[2][id / layer]);
        }

        static bool On(PorePort port, V3 p, double pad)
        {
            return PoreSpace.Coord(p, (int)port.Axis) == port.PositionMm && port.Covers(p, pad);
        }

        internal void Run(PoreRouteResult result, double target)
        {
            Sample();
            result.StepMm = step;
            double score;
            var upperRoute = Search(true, out score);
            result.UpperDiameterMm = Math.Min(result.UpperDiameterMm, 2 * (score + cellRadius + space.Guard));
            foreach (var port in new[] { inlet, outlet })
                if (!double.IsInfinity(port.RadiusMm))
                {
                    // The signed clearance is 1-Lipschitz on the entire disk.
                    double limit = Math.Max(0, space.Clearance(port.Center) + port.RadiusMm + space.Guard);
                    result.UpperDiameterMm = Math.Min(result.UpperDiameterMm, 2 * limit);
                }
            var witness = new ClearanceWitness(space, firstAxis, lastAxis, Project, step, space.Guard, token);
            var measured = new MorphClearanceResult { UpperDiameterMm = result.UpperDiameterMm, Path = new V3[0] };
            if (upperRoute.Length >= 2 && On(inlet, upperRoute[0], 0) &&
                On(outlet, upperRoute[upperRoute.Length - 1], 0))
                witness.TryRoute(upperRoute, measured);
            var route = Search(false, out score);
            if (route.Length >= 2)
            {
                witness.TryRoute(route, measured);
                if (measured.LowerDiameterMm < target && target <= measured.UpperDiameterMm)
                    witness.TryRequestedRadius(measured.Path.Length >= 2 ? measured.Path : route, target, measured);
            }
            if (measured.Path.Length >= 2) witness.RefineWitness(measured);
            if (measured.LowerDiameterMm > result.LowerDiameterMm)
            {
                if (!On(inlet, measured.Path[0], 0) || !On(outlet, measured.Path[measured.Path.Length - 1], 0))
                    throw new InvalidOperationException("Подтверждённый путь не совпал с выбранными сечениями.");
                result.LowerDiameterMm = measured.LowerDiameterMm;
                result.Path = measured.Path;
                result.Bottleneck = measured.Bottleneck;
                result.NearestSurface = measured.NearestSurface;
            }
        }

        void Project(double[] xyz)
        {
            if (betweenParallelCuts)
            {
                double lo = Math.Min(inlet.PositionMm, outlet.PositionMm),
                       hi = Math.Max(inlet.PositionMm, outlet.PositionMm);
                for (int i = firstAxis; i < xyz.Length; i += 3)
                    xyz[i] = Math.Max(lo, Math.Min(hi, xyz[i]));
            }
            inlet.Project(xyz, 0);
            outlet.Project(xyz, xyz.Length - 3);
        }

        V3[] Search(bool optimistic, out double score)
        {
            // Nearest-node Voronoi cells of every continuous centre path form a
            // 26-connected chain. Their samples may lie up to cellRadius outside
            // a marked disk. Enlarging both endpoints is essential for an upper bound.
            double pad = optimistic ? cellRadius + space.Guard : 0;
            double[] best = new double[values.Length];
            var prev = new int[values.Length];
            var heap = new ClearanceGrid.MaxHeap(best);
            for (int i = 0; i < values.Length; i++)
            {
                if (values[i] <= 0) continue;
                V3 p = Point(i);
                if (!On(inlet, p, pad) || (!optimistic && On(outlet, p, 0))) continue;
                best[i] = values[i];
                prev[i] = -1;
                heap.Raise(i);
            }
            int popped = 0;
            while (heap.Count > 0)
            {
                if ((popped++ & 1023) == 0) token.ThrowIfCancellationRequested();
                int id = heap.Pop();
                V3 p = Point(id);
                if (On(outlet, p, pad))
                {
                    score = best[id];
                    var path = new List<V3>();
                    for (int at = id; at >= 0; at = prev[at])
                        path.Add(Point(at));
                    path.Reverse();
                    return path.ToArray();
                }
                int x = id % row, y = id / row % n[1], z = id / layer;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            if ((dx | dy | dz) == 0 || (uint)(x + dx) >= n[0] || (uint)(y + dy) >= n[1] ||
                                (uint)(z + dz) >= n[2])
                                continue;
                            int j = id + dx + dy * row + dz * layer;
                            double capacity = Math.Min(best[id], values[j]);
                            if (capacity <= best[j]) continue;
                            if (!optimistic)
                            {
                                V3 edge = V3.Minus(Point(j), p);
                                double guard = .5 * (values[id] + values[j] - Math.Sqrt(V3.Dot(edge, edge)));
                                capacity = Math.Min(capacity, guard);
                                if (capacity <= best[j]) continue;
                            }
                            best[j] = capacity;
                            prev[j] = id;
                            heap.Raise(j);
                        }
            }
            score = 0;
            return new V3[0];
        }
    }
}
