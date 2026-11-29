using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    public enum ClearanceStatus
    {
        Pass,
        Fail,
        Uncertain
    }

    /// <summary>World coordinates and diameters in millimetres. Path is a continuous polyline
    /// inside the material from the first plane to the second. A sphere of diameter
    /// LowerDiameterMm can traverse it. UpperDiameterMm bounds every possible such path.</summary>
    public sealed class MorphClearanceResult
    {
        internal MeshData SourceMesh;
        internal GradingAxis SourceAxis;
        public MorphClearanceResult() { ExcludedDiameterMm = double.PositiveInfinity; }

        public double FromMm { get; internal set; }
        public double ToMm { get; internal set; }
        public double StepMm { get; internal set; }
        /// <summary>Nominal local grid spacing reached when the upper bound was tightened.
        /// An adaptive separator may also contain coarser cells.</summary>
        public double UpperStepMm { get; internal set; }
        public bool BudgetLimited { get; internal set; }
        public double LowerDiameterMm { get; internal set; }
        public double UpperDiameterMm { get; internal set; }
        /// <summary>No route admits this diameter, including equality. Infinity means no strict exclusion.</summary>
        public double ExcludedDiameterMm { get; internal set; }
        public V3[] Path { get; internal set; }
        public V3 Bottleneck { get; internal set; }
        public V3 NearestSurface { get; internal set; }
        public double PathDiameterMm { get; internal set; }

        internal MorphClearanceResult Copy() { return (MorphClearanceResult)MemberwiseClone(); }

        internal void TakeWitness(MorphClearanceResult other)
        {
            if (other == null || other.LowerDiameterMm <= LowerDiameterMm) return;
            LowerDiameterMm = other.LowerDiameterMm;
            Path = other.Path;
            Bottleneck = other.Bottleneck;
            NearestSurface = other.NearestSurface;
            PathDiameterMm = other.PathDiameterMm;
        }

        internal void ExcludeAt(double diameter)
        {
            if (!(diameter > LowerDiameterMm) || double.IsInfinity(diameter))
                throw new InvalidOperationException("Исключаемый диаметр противоречит подтверждённому пути.");
            ExcludedDiameterMm = Math.Min(ExcludedDiameterMm, diameter);
            UpperDiameterMm = Math.Min(UpperDiameterMm, diameter);
        }

        public ClearanceStatus Classify(double diameterMm)
        {
            if (!(diameterMm > 0) || double.IsInfinity(diameterMm))
                throw new ArgumentOutOfRangeException("diameterMm");
            if (diameterMm <= LowerDiameterMm) return ClearanceStatus.Pass;
            if (diameterMm >= ExcludedDiameterMm || diameterMm > UpperDiameterMm) return ClearanceStatus.Fail;
            return ClearanceStatus.Uncertain;
        }
    }

    public static partial class MorphClearance
    {
        public static void PlateauPlanes(Spec spec, MorphProfile profile, out double fromMm, out double toMm)
        {
            if (spec == null || profile == null)
                throw new ArgumentNullException(spec == null ? "spec" : "profile");
            profile.Validate(spec);
            double left = profile.Center - profile.Width / 2, right = profile.Center + profile.Width / 2;
            double low = GradedProfile.Coordinate(new V3(spec.XMin, spec.YMin, spec.ZMin), profile.Axis);
            double high = GradedProfile.Coordinate(new V3(spec.XMax, spec.YMax, spec.ZMax), profile.Axis);
            fromMm = left - Math.Min(spec.Period / 16, (left - low) / 2);
            toMm = right + Math.Min(spec.Period / 16, (high - right) / 2);
        }

        public static MorphClearanceResult Analyze(MeshData mesh, GradingAxis axis, double fromMm, double toMm,
                                                   double requestedStepMm, CancellationToken token)
        {
            if (mesh == null)
                throw new ArgumentNullException("mesh");
            if (!Enum.IsDefined(typeof(GradingAxis), axis) || !(fromMm < toMm) || double.IsInfinity(fromMm) ||
                double.IsInfinity(toMm))
                throw new ArgumentException("Некорректные плоскости измерения.");
            if (!(requestedStepMm > 0) || double.IsInfinity(requestedStepMm))
                throw new ArgumentOutOfRangeException("requestedStepMm");
            token.ThrowIfCancellationRequested();
            var solid = Plate.InspectOutput(mesh, token, null);
            var result = new MorphClearanceResult {
                SourceMesh = mesh, SourceAxis = axis, FromMm = fromMm, ToMm = toMm, Path = new V3[0]
            };
            if (!solid.ClearanceBridge(axis, fromMm, toMm, token))
                return result;
            new ClearanceGrid(solid, axis, fromMm, toMm, requestedStepMm, token).Run(result);
            return result;
        }

        /// <summary>Check a threshold on the finished material mesh. A previous result from the same
        /// unchanged mesh, axis and planes can be reused without losing its path or either bound.</summary>
        public static MorphClearanceResult CheckDiameter(MeshData mesh, GradingAxis axis, double fromMm, double toMm,
                                                         double diameter, MorphClearanceResult previous, CancellationToken token)
        {
            if (mesh == null) throw new ArgumentNullException("mesh");
            if (!Enum.IsDefined(typeof(GradingAxis), axis) || !Finite(fromMm) || !Finite(toMm) || !(fromMm < toMm))
                throw new ArgumentException("Некорректные плоскости измерения.");
            if (!Finite(diameter) || diameter <= 0) throw new ArgumentOutOfRangeException("diameter");
            token.ThrowIfCancellationRequested();
            bool reuse = previous != null && previous.SourceMesh == mesh && previous.SourceAxis == axis &&
                         previous.FromMm == fromMm && previous.ToMm == toMm;
            if (reuse && previous.Classify(diameter) != ClearanceStatus.Uncertain) return previous;

            var result = reuse ? previous.Copy() : new MorphClearanceResult {
                SourceMesh = mesh, SourceAxis = axis, FromMm = fromMm, ToMm = toMm, Path = new V3[0]
            };
            var solid = Plate.InspectOutput(mesh, token, null);
            if (!reuse && !solid.ClearanceBridge(axis, fromMm, toMm, token)) return result;
            var grid = new ClearanceGrid(solid, axis, fromMm, toMm, diameter / 4, token);
            if (reuse)
                grid.Sample();
            else
                grid.Run(result);
            if (result.Classify(diameter) == ClearanceStatus.Uncertain)
            {
                result.StepMm = grid.GridStepMm;
                result.BudgetLimited = false;
                grid.ProbeDiameter(diameter, result);
            }
            return result;
        }
    }

    internal sealed partial class SolidDomain
    {
        // Even a positive-radius path requires one outer shell extending beyond both
        // planes. A material island nested in a cavity has its own outer shell.
        internal bool ClearanceBridge(GradingAxis axis, double from, double to, CancellationToken token)
        {
            var sides = new byte[component.Length];
            for (int f = 0; f < component.Length; f++)
            {
                if ((f & 2047) == 0)
                    token.ThrowIfCancellationRequested();
                int id = component[f];
                for (int j = 0; j < 3; j++)
                {
                    double u = GradedProfile.Coordinate(Point(f, j), axis);
                    if (u < from)
                        sides[id] |= 1;
                    if (u > to)
                        sides[id] |= 2;
                }
                if (sides[id] == 3)
                    return true;
            }
            return false;
        }

        internal void ClearanceRow(double y, double z, List<double> hits)
        {
            hits.Clear();
            CollectRow(root, new V3(0, y, z), hits);
            hits.Sort();
        }

        void CollectRow(Node n, V3 p, List<double> hits)
        {
            if (p.Y < n.Min.Y || p.Y > n.Max.Y || p.Z < n.Min.Z || p.Z > n.Max.Z)
                return;
            if (n.Left != null)
            {
                CollectRow(n.Left, p, hits);
                CollectRow(n.Right, p, hits);
                return;
            }
            for (int i = n.Start; i < n.End; i++)
            {
                int f = order[i];
                V3 a = Point(f, 0), b = Point(f, 1), c = Point(f, 2);
                double den = CrossYZ(a, b, c);
                if (den == 0)
                    continue;
                if (den < 0)
                {
                    V3 swap = b;
                    b = c;
                    c = swap;
                    den = -den;
                }
                double u = CrossYZ(b, c, p), v = CrossYZ(c, a, p), w = CrossYZ(a, b, p);
                if (PositiveEdge(u, b, c) && PositiveEdge(v, c, a) && PositiveEdge(w, a, b))
                    hits.Add(a.X + ((b.X - a.X) * v + (c.X - a.X) * w) / den);
            }
        }

        internal V3 ClearanceNearest(V3 p)
        {
            double best = double.PositiveInfinity;
            int face = -1;
            NearestFace(root, p, ref best, ref face);
            V3 a = Point(face, 0), b = Point(face, 1), c = Point(face, 2);
            V3 ab = V3.Minus(b, a), bc = V3.Minus(c, b), ca = V3.Minus(a, c), normal = V3.Cross(ab, V3.Minus(c, a));
            if (V3.Dot(V3.Cross(ab, V3.Minus(p, a)), normal) >= 0 &&
                V3.Dot(V3.Cross(bc, V3.Minus(p, b)), normal) >= 0 && V3.Dot(V3.Cross(ca, V3.Minus(p, c)), normal) >= 0)
            {
                double t = V3.Dot(V3.Minus(p, a), normal) / V3.Dot(normal, normal);
                return new V3(p.X - t * normal.X, p.Y - t * normal.Y, p.Z - t * normal.Z);
            }
            V3 q = ClosestOnSide(a, b, p), r = ClosestOnSide(b, c, p), s = ClosestOnSide(c, a, p);
            if (Square(p, r) < Square(p, q))
                q = r;
            return Square(p, s) < Square(p, q) ? s : q;
        }

        static double Square(V3 a, V3 b)
        {
            V3 d = V3.Minus(a, b);
            return V3.Dot(d, d);
        }
        static V3 ClosestOnSide(V3 a, V3 b, V3 p)
        {
            V3 ab = V3.Minus(b, a);
            double t = Math.Max(0, Math.Min(1, V3.Dot(V3.Minus(p, a), ab) / V3.Dot(ab, ab)));
            return new V3(a.X + t * ab.X, a.Y + t * ab.Y, a.Z + t * ab.Z);
        }
        void NearestFace(Node n, V3 p, ref double best, ref int face)
        {
            if (BoxDistance(n, p) >= best)
                return;
            if (n.Left != null)
            {
                Node a = n.Left, b = n.Right;
                if (BoxDistance(a, p) > BoxDistance(b, p))
                {
                    Node tmp = a;
                    a = b;
                    b = tmp;
                }
                NearestFace(a, p, ref best, ref face);
                NearestFace(b, p, ref best, ref face);
                return;
            }
            for (int i = n.Start; i < n.End; i++)
            {
                int f = order[i];
                double value = TriangleDistance(Point(f, 0), Point(f, 1), Point(f, 2), p);
                if (value < best)
                {
                    best = value;
                    face = f;
                }
            }
        }
    }
}
