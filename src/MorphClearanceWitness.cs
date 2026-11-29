using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal sealed class ClearanceWitness
    {
        readonly IClearanceSpace solid;
        readonly int firstAxis, lastAxis;
        readonly Action<double[]> project;
        readonly double step, margin;
        readonly CancellationToken token;

        internal ClearanceWitness(SolidDomain solid, GradingAxis axis, double from, double to, double step,
                                  double margin, CancellationToken token)
        {
            this.solid = solid;
            firstAxis = lastAxis = (int)axis;
            project = points => {
                for (int i = firstAxis; i < points.Length; i += 3)
                    points[i] = Math.Max(from, Math.Min(to, points[i]));
                points[firstAxis] = from;
                points[points.Length - 3 + lastAxis] = to;
            };
            this.step = step;
            this.margin = margin;
            this.token = token;
        }

        internal ClearanceWitness(IClearanceSpace solid, int firstAxis, int lastAxis, Action<double[]> project,
                                  double step, double margin, CancellationToken token)
        {
            this.solid = solid;
            this.firstAxis = firstAxis;
            this.lastAxis = lastAxis;
            this.project = project;
            this.step = step;
            this.margin = margin;
            this.token = token;
        }

        static double Length(V3 a, V3 b)
        {
            V3 d = V3.Minus(a, b);
            return Math.Sqrt(V3.Dot(d, d));
        }
        static V3 Mix(V3 a, V3 b, double t)
        {
            return new V3(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), a.Z + t * (b.Z - a.Z));
        }

        internal void TryRoute(V3[] route, MorphClearanceResult result)
        {
            var local = new MorphClearanceResult { UpperDiameterMm = result.UpperDiameterMm };
            Certify(route, local);
            double[] points = Resample(route);
            double increment = .32 * step;
            var accepted = (double[])points.Clone();
            for (int round = 0; round < 9; round++)
            {
                double before = .5 * local.LowerDiameterMm;
                double target = Math.Min(.5 * result.UpperDiameterMm, before + increment);
                if (target <= before + margin)
                    break;
                Optimise(points, target);
                var path = new V3[points.Length / 3];
                for (int i = 0; i < path.Length; i++)
                    path[i] = Point(points, i);
                Certify(path, local);
                double gain = .5 * local.LowerDiameterMm - before;
                if (gain <= step * .0001)
                {
                    Array.Copy(accepted, points, points.Length);
                    increment *= .45;
                }
                else
                {
                    Array.Copy(points, accepted, points.Length);
                    if (gain < increment * .5)
                        increment *= .6;
                }
                if (increment < .002 * step)
                    break;
            }
            if (local.LowerDiameterMm <= result.LowerDiameterMm)
                return;
            result.LowerDiameterMm = local.LowerDiameterMm;
            result.Path = local.Path;
            result.Bottleneck = local.Bottleneck;
            result.NearestSurface = local.NearestSurface;
            result.PathDiameterMm = local.PathDiameterMm;
        }

        double[] Resample(V3[] route)
        {
            double length = 0;
            for (int i = 1; i < route.Length; i++)
                length += Length(route[i - 1], route[i]);
            int intervals = Math.Min(512, Math.Max(1, (int)Math.Ceiling(length / (step * .75))));
            var points = new double[3 * (intervals + 1)];
            int edge = 1;
            double used = 0;
            for (int i = 0; i <= intervals; i++)
            {
                double u = length * i / intervals;
                while (edge < route.Length - 1 && used + Length(route[edge - 1], route[edge]) < u)
                {
                    used += Length(route[edge - 1], route[edge]);
                    edge++;
                }
                V3 p = i == intervals
                           ? route[route.Length - 1]
                           : Mix(route[edge - 1], route[edge], (u - used) / Length(route[edge - 1], route[edge]));
                points[3 * i] = p.X;
                points[3 * i + 1] = p.Y;
                points[3 * i + 2] = p.Z;
            }
            return points;
        }

        // A graph can return a coarse corridor biased toward its wall. First steer
        // its centreline toward the requested radius directly, then certify all edges.
        internal void TryRequestedRadius(V3[] route, double diameter, MorphClearanceResult result)
        {
            double[] points = Resample(route);
            double radius = .5 * diameter;
            double excess = Math.Max(16 * margin, radius * .002);
            for (int pass = 0; pass < 3; pass++)
            {
                Optimise(points, radius + excess);
                var candidate = new V3[points.Length / 3];
                for (int i = 0; i < candidate.Length; i++)
                    candidate[i] = Point(points, i);
                Certify(candidate, result, .00002);
                if (result.LowerDiameterMm >= diameter)
                    return;
                excess *= 2;
            }
        }

        static V3 Point(double[] x, int i)
        {
            return new V3(x[3 * i], x[3 * i + 1], x[3 * i + 2]);
        }

        // Steer the witness off lattice nodes. The objective only proposes a curve;
        // certification against every continuous edge is independent of its convergence.
        double Objective(double[] x, double radius, double[] gradient)
        {
            Array.Clear(gradient, 0, gradient.Length);
            int count = x.Length / 3;
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                V3 p = Point(x, i);
                sum += Deficit(p, radius, gradient, i, i);
                if (i > 0)
                    sum += Deficit(Mix(p, Point(x, i - 1), .5), radius, gradient, i - 1, i);
                if (i == 0 || i == count - 1)
                    continue;
                for (int d = 0; d < 3; d++)
                {
                    int j = 3 * i + d;
                    double bend = x[j - 3] - 2 * x[j] + x[j + 3];
                    sum += .0005 * bend * bend;
                    gradient[j - 3] += .001 * bend;
                    gradient[j] -= .002 * bend;
                    gradient[j + 3] += .001 * bend;
                }
            }
            gradient[firstAxis] = gradient[gradient.Length - 3 + lastAxis] = 0;
            return sum;
        }

        double Deficit(V3 p, double radius, double[] g, int first, int second)
        {
            V3 q = solid.ClearanceNearest(p), d = V3.Minus(p, q);
            double length = Math.Sqrt(V3.Dot(d, d));
            bool inside = solid.Contains(p);
            double deficit = (inside ? length : -length) - radius;
            if (deficit >= 0)
                return 0;
            double factor = (inside ? deficit : -deficit) / Math.Max(1e-18, length);
            int a = 3 * first, b = 3 * second;
            g[a] += factor * d.X;
            g[a + 1] += factor * d.Y;
            g[a + 2] += factor * d.Z;
            g[b] += factor * d.X;
            g[b + 1] += factor * d.Y;
            g[b + 2] += factor * d.Z;
            return deficit * deficit;
        }

        static double Dot(double[] a, double[] b)
        {
            double sum = 0;
            for (int i = 0; i < a.Length; i++)
                sum += a[i] * b[i];
            return sum;
        }
        static void Add(double[] target, double[] v, double weight)
        {
            for (int i = 0; i < target.Length; i++)
                target[i] += weight * v[i];
        }

        void Optimise(double[] x, double radius)
        {
            var gradient = new double[x.Length];
            double cost = Objective(x, radius, gradient);
            var steps = new List<double[]>();
            var changes = new List<double[]>();
            var inverse = new List<double>();
            var next = new double[x.Length];
            var nextGradient = new double[x.Length];
            for (int iteration = 0; iteration < 70; iteration++)
            {
                token.ThrowIfCancellationRequested();
                var direction = (double[])gradient.Clone();
                var alpha = new double[steps.Count];
                for (int j = steps.Count - 1; j >= 0; j--)
                {
                    alpha[j] = inverse[j] * Dot(steps[j], direction);
                    Add(direction, changes[j], -alpha[j]);
                }
                int last = steps.Count - 1;
                if (last >= 0)
                {
                    double gain = 1 / (inverse[last] * Dot(changes[last], changes[last]));
                    for (int k = 0; k < direction.Length; k++)
                        direction[k] *= gain;
                }
                for (int j = 0; j < steps.Count; j++)
                    Add(direction, steps[j], alpha[j] - inverse[j] * Dot(changes[j], direction));
                double largest = 0;
                foreach (double value in direction)
                    largest = Math.Max(largest, Math.Abs(value));
                if (largest < 1e-10 * step)
                    break;
                double rate = Math.Min(1, step * .5 / largest), nextCost = cost;
                for (int trial = 0; trial < 12; trial++)
                {
                    for (int j = 0; j < x.Length; j++)
                        next[j] = x[j] - rate * direction[j];
                    project(next);
                    nextCost = Objective(next, radius, nextGradient);
                    if (nextCost < cost)
                        break;
                    rate *= .5;
                }
                if (nextCost >= cost)
                    break;
                var s = new double[x.Length];
                var y = new double[x.Length];
                for (int j = 0; j < x.Length; j++)
                {
                    s[j] = next[j] - x[j];
                    y[j] = nextGradient[j] - gradient[j];
                }
                double product = Dot(s, y);
                if (product > 1e-22)
                {
                    if (steps.Count == 6)
                    {
                        steps.RemoveAt(0);
                        changes.RemoveAt(0);
                        inverse.RemoveAt(0);
                    }
                    steps.Add(s);
                    changes.Add(y);
                    inverse.Add(1 / product);
                }
                Array.Copy(next, x, x.Length);
                Array.Copy(nextGradient, gradient, x.Length);
                if (cost - nextCost < 1e-15)
                    break;
                cost = nextCost;
            }
        }

        internal void RefineWitness(MorphClearanceResult result)
        {
            Certify(result.Path, result, .00002);
        }

        void Certify(V3[] path, MorphClearanceResult result, double relativeTolerance = .001)
        {
            CertifyPath(solid, path, result, Math.Max(4 * margin, step * relativeTolerance), margin, token);
        }

        internal static void CertifyPath(IClearanceSpace solid, V3[] path, MorphClearanceResult result,
                                         double radiusToleranceMm, double margin, CancellationToken token, int maxDepth = 18)
        {
            if (path.Length < 2 || !solid.Contains(path[0]))
                return;
            var certificate = new Certificate(solid, token, radiusToleranceMm, margin, maxDepth);
            double radius = certificate.Measure(path);
            if (2 * radius <= result.LowerDiameterMm)
                return;
            result.LowerDiameterMm = 2 * radius;
            result.Path = path;
            result.Bottleneck = certificate.Bottleneck;
            result.NearestSurface = solid.ClearanceNearest(certificate.Bottleneck);
            result.PathDiameterMm = 2 * Length(result.Bottleneck, result.NearestSurface);
        }

        sealed class Certificate
        {
            readonly IClearanceSpace solid;
            readonly CancellationToken token;
            readonly double tolerance, margin;
            readonly int maxDepth;
            internal V3 Bottleneck;
            double leastSample = double.PositiveInfinity, lower = double.PositiveInfinity;
            int queries;
            internal Certificate(IClearanceSpace solid, CancellationToken token, double tolerance, double margin, int maxDepth)
            {
                this.solid = solid;
                this.token = token;
                this.tolerance = tolerance;
                this.margin = margin;
                this.maxDepth = maxDepth;
            }
            double Sample(V3 p)
            {
                if ((queries++ & 255) == 0)
                    token.ThrowIfCancellationRequested();
                double value = solid.UnsignedDistance(p);
                if (value < leastSample)
                {
                    leastSample = value;
                    Bottleneck = p;
                }
                return value;
            }
            internal double Measure(V3[] path)
            {
                var values = new double[path.Length];
                for (int i = 0; i < path.Length; i++)
                    values[i] = Sample(path[i]);
                for (int i = 1; i < path.Length; i++)
                    Edge(path[i - 1], path[i], values[i - 1], values[i], 0);
                return Math.Max(0, lower - margin);
            }
            void Edge(V3 a, V3 b, double da, double db, int depth)
            {
                // Distance to the entire STL boundary is 1-Lipschitz. At every point
                // on this segment it is at least (da+db-length)/2. A strictly positive
                // bound keeps the whole polyline on the same side as its inside start.
                double bound = .5 * (da + db - Length(a, b));
                if (bound >= leastSample - tolerance || depth >= maxDepth || queries >= 300000)
                {
                    lower = Math.Min(lower, bound);
                    return;
                }
                V3 mid = Mix(a, b, .5);
                double dm = Sample(mid);
                Edge(a, mid, da, dm, depth + 1);
                Edge(mid, b, dm, db, depth + 1);
            }
        }
    }
}
