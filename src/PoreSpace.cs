using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // The same continuous segment certificate is used for material and pore paths.
    internal interface IClearanceSpace
    {
        bool Contains(V3 point);
        double UnsignedDistance(V3 point);
        V3 ClearanceNearest(V3 point);
    }

    internal sealed partial class SolidDomain : IClearanceSpace
    {
        bool IClearanceSpace.Contains(V3 p)
        {
            return Contains(p);
        }
        double IClearanceSpace.UnsignedDistance(V3 p)
        {
            return UnsignedDistance(p);
        }
        V3 IClearanceSpace.ClearanceNearest(V3 p)
        {
            return ClearanceNearest(p);
        }
    }

    internal sealed class PoreSpace : IClearanceSpace
    {
        internal readonly V3 Minimum, Maximum;
        internal readonly double Guard;
        readonly SolidDomain host, solid;

        internal PoreSpace(MeshData mesh, Spec spec, Plate plate, CancellationToken token)
        {
            solid = Plate.InspectOutput(mesh, token, null);
            if (plate != null) host = plate.Solid ?? Plate.InspectOutput(plate.BoundaryMesh, token, null);
            Minimum = host == null ? new V3(spec.XMin, spec.YMin, spec.ZMin) : host.Minimum;
            Maximum = host == null ? new V3(spec.XMax, spec.YMax, spec.ZMax) : host.Maximum;
            double scale = 1;
            for (int d = 0; d < 3; d++)
            {
                double a = Coord(Minimum, d), b = Coord(Maximum, d);
                if (!PorePort.Finite(a) || !PorePort.Finite(b) || !(a < b))
                    throw new ArgumentException("Границы исходной формы должны задавать объём.");
                scale = Math.Max(scale, Math.Max(Math.Abs(a), Math.Abs(b)));
            }
            Guard = 1e-10 * scale;
        }

        internal static double Coord(V3 p, int d)
        {
            return d == 0 ? p.X : d == 1 ? p.Y : p.Z;
        }

        // Signed distance to an axis-aligned bounding box, positive in its interior.
        double BoxClearance(V3 p)
        {
            double dx = Math.Min(p.X - Minimum.X, Maximum.X - p.X);
            double dy = Math.Min(p.Y - Minimum.Y, Maximum.Y - p.Y);
            double dz = Math.Min(p.Z - Minimum.Z, Maximum.Z - p.Z);
            double nearest = Math.Min(dx, Math.Min(dy, dz));
            if (nearest >= 0) return nearest;
            dx = Math.Min(0, dx);
            dy = Math.Min(0, dy);
            dz = Math.Min(0, dz);
            return -Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        V3 BoxNearest(V3 p)
        {
            V3 q =
                new V3(Math.Max(Minimum.X, Math.Min(Maximum.X, p.X)), Math.Max(Minimum.Y, Math.Min(Maximum.Y, p.Y)),
                       Math.Max(Minimum.Z, Math.Min(Maximum.Z, p.Z)));
            double inside = BoxClearance(p);
            if (inside <= 0) return q;
            if (p.X - Minimum.X == inside)
                q.X = Minimum.X;
            else if (Maximum.X - p.X == inside)
                q.X = Maximum.X;
            else if (p.Y - Minimum.Y == inside)
                q.Y = Minimum.Y;
            else if (Maximum.Y - p.Y == inside)
                q.Y = Maximum.Y;
            else if (p.Z - Minimum.Z == inside)
                q.Z = Minimum.Z;
            else
                q.Z = Maximum.Z;
            return q;
        }

        public bool Contains(V3 p)
        {
            return (host == null ? BoxClearance(p) > 0 : host.Contains(p)) && !solid.Contains(p);
        }

        public double UnsignedDistance(V3 p)
        {
            return Math.Min(host == null ? Math.Abs(BoxClearance(p)) : host.UnsignedDistance(p),
                            solid.UnsignedDistance(p));
        }

        public V3 ClearanceNearest(V3 p)
        {
            V3 a = host == null ? BoxNearest(p) : host.ClearanceNearest(p);
            V3 b = solid.ClearanceNearest(p), da = V3.Minus(a, p), db = V3.Minus(b, p);
            return V3.Dot(da, da) <= V3.Dot(db, db) ? a : b;
        }

        // Minimum of two signed 1-Lipschitz fields: positive only in a pore.
        internal double Clearance(V3 p)
        {
            double a = host == null ? BoxClearance(p) : (host.Contains(p) ? 1 : -1) * host.UnsignedDistance(p);
            double b = (solid.Contains(p) ? -1 : 1) * solid.UnsignedDistance(p);
            return Math.Min(a, b);
        }

        internal void SampleRow(double[] xs, double y, double z, double[] values, int start, List<double> outer,
                                List<double> obstacles)
        {
            if (host != null) host.ClearanceRow(y, z, outer);
            solid.ClearanceRow(y, z, obstacles);
            int h = 0, t = 0;
            for (int x = 0; x < xs.Length; ++x)
            {
                double px = xs[x];
                while (h < outer.Count && outer[h] <= px)
                    ++h;
                while (t < obstacles.Count && obstacles[t] <= px)
                    ++t;
                V3 p = new V3(px, y, z);
                // Zero is a conservative upper estimate at all non-pore samples.
                // The continuous witness is always checked against both boundaries.
                if ((host == null || (h & 1) == 1) && (t & 1) == 0) values[start + x] = UnsignedDistance(p);
            }
        }
    }
}
