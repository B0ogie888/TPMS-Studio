using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // Integrate an outward-oriented triangle shell between parallel planes by
    // Gauss' theorem. Choose a flux transverse to the grading axis: the two
    // measurement planes contribute exactly zero flux, even for disconnected cuts.
    internal sealed class GradedVolumes
    {
        readonly GradingAxis axis, transverse;
        readonly double origin;
        readonly double[] cuts, positions, region;
        readonly int[] from, to;
        internal double[] Positions { get { return positions; } }
        internal double[] Region { get { return region; } }

        internal GradedVolumes(Spec spec, Plate plate, GradingAxis axis, double[] limits, CancellationToken token,
            string[] regionNames = null, double refineFrom = double.NaN, double refineTo = double.NaN)
        {
            this.axis = axis;
            transverse = (GradingAxis)(((int)axis + 1) % 3);
            origin = GradedProfile.Coordinate(new V3(spec.XMin, spec.YMin, spec.ZMin), transverse);
            if (limits == null || limits.Length < 2 || limits.Length % 2 != 0)
                throw new ArgumentException("Нужны пары границ измерительных объёмов.");
            int plateauCount = limits.Length / 2;
            var low = new List<double>();
            var high = new List<double>();
            for (int i = 0; i < plateauCount; i++)
            {
                low.Add(limits[2*i]); high.Add(limits[2*i+1]);
            }
            double minimum = GradedProfile.Coordinate(new V3(spec.XMin, spec.YMin, spec.ZMin), axis);
            double maximum = GradedProfile.Coordinate(new V3(spec.XMax, spec.YMax, spec.ZMax), axis);
            var centers = new List<double>();
            double available = maximum - minimum - spec.Period;
            bool refineWindows = refineFrom <= refineTo;
            if (available >= 0)
            {
                // Cover both ends. A bounded sample count also permits slender models.
                int steps = Math.Min(256, (int)Math.Ceiling(available / (.25 * spec.Period)));
                for (int i = 0; i <= steps; i++)
                {
                    double start = minimum + (steps == 0 ? 0 : available * i / steps);
                    centers.Add(start + .5 * spec.Period);
                    if (!refineWindows)
                    {
                        low.Add(start);
                        high.Add(i == steps ? maximum : start + spec.Period);
                    }
                }
                if (refineWindows)
                {
                    double half = .5 * spec.Period;
                    double first = Math.Max(minimum+half, refineFrom);
                    double last = Math.Min(maximum-half, refineTo);
                    var sorted = new SortedSet<double>(centers);
                    if (first <= last)
                    {
                        int intervals = (int)Math.Ceiling(32*(last-first)/spec.Period);
                        for (int i = 0; i <= intervals; i++)
                            sorted.Add(i == intervals ? last : first+(last-first)*i/intervals);
                    }
                    centers.Clear();
                    foreach (double center in sorted)
                    {
                        centers.Add(center);
                        low.Add(Math.Max(minimum,center-half));
                        high.Add(Math.Min(maximum,center+half));
                    }
                }
            }
            positions = centers.ToArray();
            var planes = new SortedSet<double>(low);
            planes.UnionWith(high);
            cuts = new double[planes.Count];
            planes.CopyTo(cuts);
            from = new int[low.Count];
            to = new int[low.Count];
            for (int i = 0; i < from.Length; i++)
            {
                from[i] = Array.BinarySearch(cuts, low[i]);
                to[i] = Array.BinarySearch(cuts, high[i]);
            }
            if (plate == null)
            {
                double area = Porosity.RegionVolumeMm3(spec, null) / (maximum - minimum);
                region = new double[from.Length];
                for (int i = 0; i < region.Length; i++) region[i] = (high[i] - low[i]) * area;
            }
            else region = Measure(plate.BoundaryMesh, token);
            double epsilon = Porosity.RegionVolumeMm3(spec, plate) * 1e-12;
            for (int i = 0; i < region.Length; i++)
            {
                if (region[i] > epsilon) continue;
                if (i < plateauCount)
                {
                    string name = regionNames == null ? "плато " + (i+1) : regionNames[i];
                    throw new ArgumentException(String.Format(System.Globalization.CultureInfo.GetCultureInfo("ru-RU"),
                        "Нет разрешимого объёма исходной детали в области «{0}», {1} от {2:G7} до {3:G7} мм. Переместите переходы.",
                        name, axis, low[i], high[i]));
                }
                region[i] = 0;
            }
        }

        internal double[] Measure(MeshData mesh, CancellationToken token)
        {
            var partial = new double[cuts.Length];
            var suffix = new double[cuts.Length + 1];
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                V3 a = mesh.Vertices[mesh.Indices[i]], b = mesh.Vertices[mesh.Indices[i+1]], c = mesh.Vertices[mesh.Indices[i+2]];
                V3 normal = V3.Cross(V3.Minus(b,a), V3.Minus(c,a));
                double area = .5 * GradedProfile.Coordinate(normal, transverse);
                if (area == 0) continue;
                double ua = GradedProfile.Coordinate(a,axis), ub = GradedProfile.Coordinate(b,axis), uc = GradedProfile.Coordinate(c,axis);
                double qa = GradedProfile.Coordinate(a,transverse) - origin;
                double qb = GradedProfile.Coordinate(b,transverse) - origin;
                double qc = GradedProfile.Coordinate(c,transverse) - origin;
                Sort(ref ua,ref ub,ref qa,ref qb);
                Sort(ref ub,ref uc,ref qb,ref qc);
                Sort(ref ua,ref ub,ref qa,ref qb);
                double full = area * (qa + qb + qc) / 3;
                int end = LowerBound(uc);
                suffix[end] += full;
                for (int j = LowerBound(ua); j < end; j++)
                {
                    double h = cuts[j];
                    if (h <= ua) continue;
                    // The submerged polygon is either a triangle or the full face
                    // minus its top triangle. Integrate its linear flux at its centroid.
                    if (h < ub)
                    {
                        double ab = (h-ua)/(ub-ua), ac = (h-ua)/(uc-ua);
                        partial[j] += area * ab * ac * (qa + (ab*(qb-qa) + ac*(qc-qa))/3);
                    }
                    else
                    {
                        double ca = (uc-h)/(uc-ua), cb = (uc-h)/(uc-ub);
                        partial[j] += full - area * ca * cb * (qc + (ca*(qa-qc) + cb*(qb-qc))/3);
                    }
                }
            }
            double sum = 0;
            for (int i = 0; i < partial.Length; i++)
            {
                sum += suffix[i];
                partial[i] += sum;
            }
            var volumes = new double[from.Length];
            for (int i = 0; i < volumes.Length; i++)
                volumes[i] = Math.Max(0, partial[to[i]] - partial[from[i]]);
            return volumes;
        }

        int LowerBound(double value)
        {
            int lo = 0, hi = cuts.Length;
            while (lo < hi)
            {
                int mid = lo + (hi-lo)/2;
                if (cuts[mid] < value) lo = mid+1;
                else hi = mid;
            }
            return lo;
        }

        static void Sort(ref double u, ref double v, ref double q, ref double r)
        {
            if (u <= v) return;
            double t = u; u = v; v = t;
            t = q; q = r; r = t;
        }
    }
}
