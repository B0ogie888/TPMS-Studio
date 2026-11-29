using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // Parallel-line quadrature. The sorted triangle intersections give exact solid
    // intervals on each sampled line; nested cavities and separate components use parity.
    internal sealed class DepthRays
    {
        internal readonly int Nu, Nv, Axis;
        internal readonly double Area;
        readonly double u0, v0, du, dv;

        internal static int ChooseAxis(MeshData boundary, int[] selection)
        {
            var area = new double[3];
            foreach (int face in selection)
            {
                int i = 3 * face;
                V3 a = boundary.Vertices[boundary.Indices[i]], b = boundary.Vertices[boundary.Indices[i + 1]];
                V3 c = boundary.Vertices[boundary.Indices[i + 2]], n = V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
                area[0] += Math.Abs(n.X);
                area[1] += Math.Abs(n.Y);
                area[2] += Math.Abs(n.Z);
            }
            return area[0] >= area[1] && area[0] >= area[2] ? 0 : area[1] >= area[2] ? 1 : 2;
        }

        internal static double Component(V3 p, int i) { return i == 0 ? p.X : i == 1 ? p.Y : p.Z; }

        internal DepthRays(Spec spec, int axis, int nu, int nv)
        {
            Axis = axis;
            Nu = nu;
            Nv = nv;
            int ua = (axis + 1) % 3, va = (axis + 2) % 3;
            V3 lo = new V3(spec.XMin, spec.YMin, spec.ZMin), hi = new V3(spec.XMax, spec.YMax, spec.ZMax);
            u0 = Component(lo, ua);
            v0 = Component(lo, va);
            du = (Component(hi, ua) - u0) / nu;
            dv = (Component(hi, va) - v0) / nv;
            Area = du * dv;
        }

        internal V3 Point(int line, double s)
        {
            double u = u0 + (line % Nu + .5) * du, v = v0 + (line / Nu + .5) * dv;
            return Axis == 0 ? new V3(s, u, v) : Axis == 1 ? new V3(v, s, u) : new V3(u, v, s);
        }

        struct P
        {
            internal double U, V, S;
        }
        P Project(V3 p)
        {
            return new P { S = Component(p, Axis), U = Component(p, (Axis + 1) % 3), V = Component(p, (Axis + 2) % 3) };
        }
        static double Edge(P a, P b, double u, double v) { return (a.U - u) * (b.V - v) - (a.V - v) * (b.U - u); }
        static bool Included(double e, P a, P b)
        {
            return e > 0 || (e == 0 && (b.V > a.V || (b.V == a.V && b.U < a.U)));
        }

        internal List<double>[] Intersections(MeshData mesh, CancellationToken token)
        {
            var hits = new List<double>[Nu * Nv];
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                P a = Project(mesh.Vertices[mesh.Indices[i]]), b = Project(mesh.Vertices[mesh.Indices[i + 1]]);
                P c = Project(mesh.Vertices[mesh.Indices[i + 2]]);
                double determinant = Edge(a, b, c.U, c.V);
                if (determinant == 0) continue;
                if (determinant < 0)
                {
                    P temp = b;
                    b = c;
                    c = temp;
                    determinant = -determinant;
                }
                int uMin = Math.Max(0, (int)Math.Ceiling((Math.Min(a.U, Math.Min(b.U, c.U)) - u0) / du - .5 - 1e-10));
                int uMax =
                    Math.Min(Nu - 1, (int)Math.Floor((Math.Max(a.U, Math.Max(b.U, c.U)) - u0) / du - .5 + 1e-10));
                int vMin = Math.Max(0, (int)Math.Ceiling((Math.Min(a.V, Math.Min(b.V, c.V)) - v0) / dv - .5 - 1e-10));
                int vMax =
                    Math.Min(Nv - 1, (int)Math.Floor((Math.Max(a.V, Math.Max(b.V, c.V)) - v0) / dv - .5 + 1e-10));
                for (int j = vMin; j <= vMax; j++)
                {
                    if ((j & 255) == 0) token.ThrowIfCancellationRequested();
                    double v = v0 + (j + .5) * dv;
                    for (int k = uMin; k <= uMax; k++)
                    {
                        double u = u0 + (k + .5) * du;
                        double wa = Edge(b, c, u, v), wb = Edge(c, a, u, v), wc = Edge(a, b, u, v);
                        if (!Included(wa, b, c) || !Included(wb, c, a) || !Included(wc, a, b)) continue;
                        int line = j * Nu + k;
                        if (hits[line] == null) hits[line] = new List<double>();
                        hits[line].Add(a.S + (wb * (b.S - a.S) + wc * (c.S - a.S)) / determinant);
                    }
                }
            }
            for (int i = 0; i < hits.Length; i++)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                if (hits[i] == null) continue;
                if ((hits[i].Count & 1) != 0)
                    throw new ArgumentException("Не удалось разрешить пересечения замкнутой оболочки при измерении " +
                                                "глубины. Попробуйте другую детализацию.");
                hits[i].Sort();
            }
            return hits;
        }
    }
}
