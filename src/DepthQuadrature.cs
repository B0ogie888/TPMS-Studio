using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal sealed class DepthBins
    {
        internal readonly double[] Edges;
        internal readonly int[] Plateau, Chart;
        internal readonly int ChartCount, ZoneCount;
        internal readonly double ChartWidth;

        internal DepthBins(double[] limits, double maximum, double period)
        {
            ZoneCount = limits.Length / 2;
            ChartWidth = Math.Max(maximum / 48, Math.Min(period / 4, maximum / 12));
            ChartCount = Math.Max(1, (int)Math.Ceiling(maximum / ChartWidth));
            var edges = new SortedSet<double>();
            for (int i = 1; i < limits.Length - 1; i++) edges.Add(limits[i]);
            for (int i = 1; i < ChartCount; i++) edges.Add(i * ChartWidth);
            Edges = new double[edges.Count];
            edges.CopyTo(Edges);
            Plateau = new int[Edges.Length + 1];
            Chart = new int[Plateau.Length];
            for (int i = 0; i < Plateau.Length; i++)
            {
                double depth = i == 0 ? 0 : Edges[i - 1];
                Plateau[i] = -1;
                for (int j = 0; j < ZoneCount; j++)
                    if (depth >= limits[2 * j] && depth < limits[2 * j + 1]) Plateau[i] = j;
                Chart[i] = Math.Min(ChartCount - 1, (int)Math.Floor(depth / ChartWidth + 1e-12));
            }
        }

        internal int Bin(double value)
        {
            int lo = 0, hi = Edges.Length;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (value >= Edges[mid])
                    lo = mid + 1;
                else
                    hi = mid;
            }
            return lo;
        }
    }

    internal sealed class DepthTotals
    {
        internal readonly double[] Zones, Histogram;
        internal readonly double[,] Subgrid;
        internal double AllIntervals;
        internal DepthTotals(DepthBins bins)
        {
            Zones = new double[bins.ZoneCount];
            Subgrid = new double[bins.ZoneCount, 4];
            Histogram = new double[bins.ChartCount];
        }

        internal void Accumulate(DepthBins bins, int index, int parity, double volume)
        {
            int zone = bins.Plateau[index];
            if (zone >= 0)
            {
                Zones[zone] += volume;
                Subgrid[zone, parity] += volume;
            }
            Histogram[bins.Chart[index]] += volume;
        }
    }

    internal sealed class DepthQuadrature
    {
        struct Segment
        {
            internal double Start, End;
            internal int Bin;
            internal Segment(double start, double end, int bin)
            {
                Start = start;
                End = end;
                Bin = bin;
            }
        }
        readonly DepthRays rays;
        readonly DepthSurface surface;
        readonly DepthBins bins;
        readonly double maxStep, chordTolerance;
        readonly List<Segment>[] segments;
        readonly CancellationToken cancel;
        internal readonly DepthTotals Region;
        internal double Maximum { get; private set; }

        internal static double EstimateMaximum(DepthRays rays, List<double>[] hits, MeshData boundary,
                                               DepthSurface surface, double period, CancellationToken token)
        {
            double maximum = 0;
            for (int i = 0; i < boundary.Vertices.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                maximum = Math.Max(maximum, surface.Distance(boundary.Vertices[i]));
            }
            // As well as boundary vertices, include witnesses inside the solid:
            // the maximum may lie on the medial axis of a closed selected shell.
            for (int i = 0; i < hits.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var line = hits[i];
                if (line == null) continue;
                for (int j = 0; j < line.Count; j += 2)
                {
                    double lo = line[j], span = line[j + 1] - lo;
                    int steps = Math.Max(2, (int)Math.Ceiling(span / (period / 3)));
                    for (int k = 0; k <= steps; k++)
                        maximum = Math.Max(maximum, surface.Distance(rays.Point(i, lo + span * k / steps)));
                }
            }
            return maximum;
        }

        internal DepthQuadrature(DepthRays rays, List<double>[] hits, DepthSurface surface, DepthBins bins,
                                 double maxStep, double initialMax, CancellationToken token)
        {
            this.rays = rays;
            this.surface = surface;
            this.bins = bins;
            this.maxStep = maxStep;
            chordTolerance = maxStep / 64;
            Maximum = initialMax;
            cancel = token;
            Region = new DepthTotals(bins);
            segments = new List<Segment>[hits.Length];
            for (int i = 0; i < hits.Length; i++)
            {
                if ((i & 127) == 0) token.ThrowIfCancellationRequested();
                var line = hits[i];
                if (line == null) continue;
                segments[i] = new List<Segment>();
                int parity = (i % rays.Nu & 1) + 2 * ((i / rays.Nu) & 1);
                for (int j = 0; j < line.Count; j += 2)
                {
                    double a = line[j], b = line[j + 1];
                    if (b > a) Split(i, a, b, Depth(i, a), Depth(i, b));
                }
                foreach (var part in segments[i])
                {
                    double volume = (part.End - part.Start) * rays.Area;
                    Region.Accumulate(bins, part.Bin, parity, volume);
                    Region.AllIntervals += volume;
                }
            }
        }

        double Depth(int line, double coordinate)
        {
            double d = surface.Distance(rays.Point(line, coordinate));
            Maximum = Math.Max(Maximum, d);
            return d;
        }

        void Split(int i, double a, double b, double da, double db)
        {
            double length = b - a;
            // Distance to a set is 1-Lipschitz. Entire intervals outside any threshold
            // crossing need no further samples. Equality means a linear distance here.
            double low = Math.Max(0, .5 * (da + db - length)), high = .5 * (da + db + length);
            int bin = bins.Bin(low);
            if (bin == bins.Bin(high))
            {
                Append(i, a, b, bin);
                return;
            }
            if (Math.Abs(db - da) >= length * (1 - 1e-12))
            {
                Linear(i, a, b, da, db);
                return;
            }
            cancel.ThrowIfCancellationRequested();
            double mid = a + length / 2;
            if (mid <= a || mid >= b)
            {
                Linear(i, a, b, da, db);
                return;
            }
            double dm = Depth(i, mid);
            if (length <= chordTolerance || (length <= maxStep && Math.Abs(dm - .5 * (da + db)) <= chordTolerance))
            {
                Linear(i, a, mid, da, dm);
                Linear(i, mid, b, dm, db);
                return;
            }
            Split(i, a, mid, da, dm);
            Split(i, mid, b, dm, db);
        }

        void Linear(int line, double a, double b, double da, double db)
        {
            int first = bins.Bin(da), last = bins.Bin(db);
            double previous = a;
            if (first != last)
            {
                int direction = first < last ? 1 : -1;
                for (int bin = first; bin != last; bin += direction)
                {
                    double depth = bins.Edges[direction > 0 ? bin : bin - 1];
                    double cut = a + (b - a) * (depth - da) / (db - da);
                    Append(line, previous, cut, bin);
                    previous = cut;
                }
            }
            Append(line, previous, b, last);
        }

        void Append(int line, double a, double b, int bin)
        {
            if (!(b > a)) return;
            var parts = segments[line];
            int n = parts.Count;
            if (n > 0 && parts[n - 1].Bin == bin && parts[n - 1].End == a)
                parts[n - 1] = new Segment(parts[n - 1].Start, b, bin);
            else
                parts.Add(new Segment(a, b, bin));
        }

        internal DepthTotals Measure(MeshData mesh)
        {
            var material = rays.Intersections(mesh, cancel);
            var result = new DepthTotals(bins);
            for (int i = 0; i < material.Length; i++)
            {
                if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                var line = material[i];
                if (line == null) continue;
                var parts = segments[i];
                int parity = (i % rays.Nu & 1) + 2 * ((i / rays.Nu) & 1);
                int start = 0;
                for (int j = 0; j < line.Count; j += 2)
                {
                    double a = line[j], b = line[j + 1];
                    result.AllIntervals += (b - a) * rays.Area;
                    if (parts == null) continue;
                    while (start < parts.Count && parts[start].End <= a) start++;
                    for (int k = start; k < parts.Count && parts[k].Start < b; k++)
                    {
                        var part = parts[k];
                        double overlap = Math.Min(part.End, b) - Math.Max(part.Start, a);
                        if (overlap > 0) result.Accumulate(bins, part.Bin, parity, overlap * rays.Area);
                    }
                }
            }
            return result;
        }
    }
}
