using System;
using System.Threading;

namespace TpmsStudio
{
    /// <summary>A portal selects centre positions on an interior section in world millimetres.</summary>
    public sealed class PorePort
    {
        public GradingAxis Axis { get; private set; }
        public double PositionMm { get; private set; }
        public V3 Center { get; private set; }
        public double RadiusMm { get; private set; }

        public PorePort(GradingAxis axis, double positionMm)
        {
            if (!Enum.IsDefined(typeof(GradingAxis), axis) || !Finite(positionMm))
                throw new ArgumentException("Проверьте ось и координату сечения.");
            Axis = axis;
            PositionMm = positionMm;
            RadiusMm = double.PositiveInfinity;
        }

        public PorePort(GradingAxis axis, V3 center, double radiusMm) : this(axis, PoreSpace.Coord(center, (int)axis))
        {
            if (!(radiusMm > 0) || !Finite(radiusMm) || !Finite(center.X) || !Finite(center.Y) || !Finite(center.Z))
                throw new ArgumentException(
                    "Область на сечении должна иметь конечные координаты и положительный радиус.");
            Center = center;
            RadiusMm = radiusMm;
        }

        internal static bool Finite(double value)
        {
            return !double.IsInfinity(value) && !double.IsNaN(value);
        }
        internal bool Same(PorePort other)
        {
            return other != null && Axis == other.Axis && PositionMm == other.PositionMm &&
                   RadiusMm == other.RadiusMm && Center.X == other.Center.X && Center.Y == other.Center.Y &&
                   Center.Z == other.Center.Z;
        }

        internal bool OverlapsOnSamePlane(PorePort other)
        {
            if (Axis != other.Axis || PositionMm != other.PositionMm) return false;
            return Covers(other.Center, other.RadiusMm);
        }

        internal bool Covers(V3 p, double pad)
        {
            if (double.IsPositiveInfinity(RadiusMm)) return true;
            int a = ((int)Axis + 1) % 3, b = ((int)Axis + 2) % 3;
            double x = PoreSpace.Coord(p, a) - PoreSpace.Coord(Center, a);
            double y = PoreSpace.Coord(p, b) - PoreSpace.Coord(Center, b);
            return x * x + y * y <= (RadiusMm + pad) * (RadiusMm + pad);
        }

        internal void Project(double[] xyz, int index)
        {
            xyz[index + (int)Axis] = PositionMm;
            if (double.IsPositiveInfinity(RadiusMm)) return;
            int a = ((int)Axis + 1) % 3, b = ((int)Axis + 2) % 3;
            double ca = PoreSpace.Coord(Center, a), cb = PoreSpace.Coord(Center, b);
            double x = xyz[index + a] - ca, y = xyz[index + b] - cb;
            double length = Math.Sqrt(x * x + y * y);
            if (length > RadiusMm)
            {
                // Round toward the interior so the exported endpoint remains on the disk.
                double factor = RadiusMm * (1 - 1e-14) / length;
                xyz[index + a] = ca + x * factor;
                xyz[index + b] = cb + y * factor;
            }
        }
    }

    public sealed class PoreRouteResult
    {
        internal PorePort Inlet, Outlet;
        internal MeshData Mesh;
        internal Plate Host;
        internal V3 Minimum, Maximum;
        internal PoreSpace Space;
        internal double StrictExclusion = double.PositiveInfinity;
        internal double LastRequested;
        public double LowerDiameterMm { get; internal set; }
        public double UpperDiameterMm { get; internal set; }
        public double StepMm { get; internal set; }
        public V3[] Path { get; internal set; }
        public V3 Bottleneck { get; internal set; }
        public V3 NearestSurface { get; internal set; }

        public ClearanceStatus Classify(double diameterMm)
        {
            if (!PorePort.Finite(diameterMm) || diameterMm <= 0) throw new ArgumentOutOfRangeException("diameterMm");
            if (diameterMm <= LowerDiameterMm) return ClearanceStatus.Pass;
            if (diameterMm > UpperDiameterMm || diameterMm >= StrictExclusion) return ClearanceStatus.Fail;
            return ClearanceStatus.Uncertain;
        }

        internal PoreRouteResult Copy()
        {
            return (PoreRouteResult)MemberwiseClone();
        }
    }

    public static class PoreRoute
    {
        public static PoreRouteResult CheckDiameter(MeshData mesh, Spec spec, Plate plate, PorePort inlet,
                                                    PorePort outlet, double diameterMm, PoreRouteResult previous,
                                                    CancellationToken token)
        {
            if (mesh == null || spec == null || inlet == null || outlet == null)
                throw new ArgumentNullException(mesh == null    ? "mesh"
                                                : spec == null  ? "spec"
                                                : inlet == null ? "inlet"
                                                                : "outlet");
            if (!PorePort.Finite(diameterMm) || diameterMm <= 0) throw new ArgumentOutOfRangeException("diameterMm");
            if (inlet.OverlapsOnSamePlane(outlet))
                throw new ArgumentException("На одном сечении выберите две отдельные области входа и выхода.");
            token.ThrowIfCancellationRequested();
            V3 lo = new V3(spec.XMin, spec.YMin, spec.ZMin), hi = new V3(spec.XMax, spec.YMax, spec.ZMax);
            bool reuse = previous != null && previous.Mesh == mesh && previous.Host == plate &&
                         lo.Equals(previous.Minimum) && hi.Equals(previous.Maximum) && inlet.Same(previous.Inlet) &&
                         outlet.Same(previous.Outlet);
            if (reuse &&
                (previous.Classify(diameterMm) != ClearanceStatus.Uncertain || previous.LastRequested == diameterMm))
                return previous;
            var space = reuse ? previous.Space : new PoreSpace(mesh, spec, plate, token);
            foreach (var port in new[] { inlet, outlet })
                if (port.PositionMm <= PoreSpace.Coord(space.Minimum, (int)port.Axis) ||
                    port.PositionMm >= PoreSpace.Coord(space.Maximum, (int)port.Axis))
                    throw new ArgumentException("Сечение входа и выхода должно лежать внутри исходной формы.");
            var result = reuse ? previous.Copy()
                               : new PoreRouteResult {
                                     Space = space,   Mesh = mesh,      Host = plate,
                                     Minimum = lo,    Maximum = hi,     Inlet = inlet,
                                     Outlet = outlet, Path = new V3[0], UpperDiameterMm = double.PositiveInfinity
                                 };
            result.LastRequested = diameterMm;
            // Try to exclude a new threshold before sampling another grid. A failed
            // exclusion never rules out a route; search again for its requested radius.
            if (reuse && Excluded(space, inlet, outlet, diameterMm, result, token)) return result;
            double extent = Math.Max(space.Maximum.X - space.Minimum.X,
                                     Math.Max(space.Maximum.Y - space.Minimum.Y, space.Maximum.Z - space.Minimum.Z));
            double requested = Math.Min(extent / 72, Math.Max(extent / 240, diameterMm / 6));
            var grid = new PoreRouteGrid(space, inlet, outlet, requested, token);
            grid.Run(result, diameterMm);
            if (!reuse && result.Classify(diameterMm) == ClearanceStatus.Uncertain)
                Excluded(space, inlet, outlet, diameterMm, result, token);
            return result;
        }

        static bool Excluded(PoreSpace space, PorePort inlet, PorePort outlet, double diameterMm,
                             PoreRouteResult result, CancellationToken token)
        {
            if (PoreRouteSeparator.Excludes(space, inlet, outlet, diameterMm, token))
            {
                result.StrictExclusion = Math.Min(result.StrictExclusion, diameterMm);
                result.UpperDiameterMm = Math.Min(result.UpperDiameterMm, diameterMm);
                return true;
            }
            return false;
        }
    }
}
