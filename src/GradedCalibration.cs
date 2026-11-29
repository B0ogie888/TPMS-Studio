using System;
using System.Globalization;
using System.Threading;

namespace TpmsStudio
{
    // Integrate the linear nodal field over the six Freudenthal tetrahedra used
    // by the STL builder. A whole periodic cell is sufficient at each resolution.
    internal sealed class GradedCalibration
    {
        const int Intervals = 48;
        readonly double[] walls = new double[Intervals + 1], percentage = new double[Intervals + 1];
        static readonly int[] tetra = { 0,1,3,7, 0,5,1,7, 0,3,2,7, 0,2,6,7, 0,4,5,7, 0,6,4,7 };

        internal GradedCalibration(Spec spec, CancellationToken token)
        {
            int n = spec.Samples, row = n + 1, layer = row * row;
            double k = 2 * Math.PI / spec.Period;
            var s = new double[row];
            var c = new double[row];
            for (int i = 0; i <= n; i++)
            {
                double phase = (i % n) * (2 * Math.PI / n);
                s[i] = Math.Sin(phase);
                c[i] = Math.Cos(phase);
            }
            var field = new double[row * layer];
            int node = 0;
            for (int z = 0; z <= n; z++)
            {
                token.ThrowIfCancellationRequested();
                for (int y = 0; y <= n; y++)
                for (int x = 0; x <= n; x++)
                {
                    V3 gradient;
                    double f = Geometry.EvaluateField(spec.Kind, s[x], s[y], s[z],
                        c[x], c[y], c[z], out gradient);
                    field[node++] = f / (k * Math.Max(.5, Math.Sqrt(V3.Dot(gradient, gradient))));
                }
            }
            double minimum = Geometry.MinimumWallMm, maximum = Geometry.MaximumWallFraction * spec.Period;
            for (int i = 0; i <= Intervals; i++) walls[i] = minimum + (maximum - minimum) * i / Intervals;
            walls[Intervals] = maximum;
            int[] offsets = { 0, 1, row, row + 1, layer, layer + 1, layer + row, layer + row + 1 };
            for (int z = 0; z < n; z++)
            for (int y = 0; y < n; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = 0; x < n; x++)
                {
                    int start = z * layer + y * row + x;
                    for (int j = 0; j < tetra.Length; j += 4)
                    {
                        double a = field[start + offsets[tetra[j]]], b = field[start + offsets[tetra[j+1]]];
                        double d = field[start + offsets[tetra[j+3]]], c0 = field[start + offsets[tetra[j+2]]];
                        Order(ref a, ref b); Order(ref c0, ref d); Order(ref a, ref c0);
                        Order(ref b, ref d); Order(ref b, ref c0);
                        for (int i = 0; i <= Intervals; i++)
                        {
                            double h = 0.5 * walls[i];
                            percentage[i] += Below(a,b,c0,d,h) - Below(a,b,c0,d,-h);
                        }
                    }
                }
            }
            double tetraCount = 6.0*n*n*n;
            for (int i = 0; i <= Intervals; i++) percentage[i] = 100 * (1 - percentage[i] / tetraCount);
        }

        static void Order(ref double a, ref double b)
        {
            if (a <= b) return;
            double t = a; a = b; b = t;
        }

        // Volume fraction below a linear level. For two low vertices the cut
        // polyhedron is a triangular prism split into three tetrahedra.
        static double Below(double a, double b, double c, double d, double level)
        {
            if (level <= a) return 0;
            if (level >= d) return 1;
            if (level < b)
                return ((level-a)/(b-a)) * ((level-a)/(c-a)) * ((level-a)/(d-a));
            if (level >= c)
                return 1 - ((d-level)/(d-a)) * ((d-level)/(d-b)) * ((d-level)/(d-c));
            double ac = (level-a)/(c-a), ad = (level-a)/(d-a);
            double bc = (level-b)/(c-b), bd = (level-b)/(d-b);
            return bc*bd + ac*ad*(1-bd) + ac*bd*(1-bc);
        }

        internal double Wall(double target)
        {
            if (target >= percentage[0]) return walls[0];
            for (int i = 1; i <= Intervals; i++)
            {
                if (target < percentage[i]) continue;
                double t = (percentage[i-1] - target) / (percentage[i-1] - percentage[i]);
                return walls[i-1] + t * (walls[i] - walls[i-1]);
            }
            return walls[Intervals];
        }

        internal double Curvature(double a, double b)
        {
            double first = Wall(a), last = Wall(b);
            if (last == first) return 0;
            double middle = Wall(.5 * (a + b));
            // Bound the quadratic correction to keep the inverse monotone.
            return Math.Max(-1, Math.Min(1, 4 * ((middle - first)/(last - first) - .5)));
        }

        internal static void CheckTargetRanges(double[] targets, double[] minima, double[] maxima, double tolerance)
        {
            for (int i = 0; i < targets.Length; i++)
            {
                if (targets[i] >= minima[i] - tolerance && targets[i] <= maxima[i] + tolerance) continue;
                throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                    "Для плато {0} цель {1:G6} % недостижима. При предельных толщинах стенки расчётный диапазон " +
                    "в этой части детали составляет {2:G6}–{3:G6} %. Измените цель, период или детализацию.",
                    i + 1, targets[i], minima[i], maxima[i]));
            }
        }
    }
}
