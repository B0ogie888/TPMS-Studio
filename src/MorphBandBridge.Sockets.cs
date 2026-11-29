using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        // A coarse STL triangle can cross both cutting planes without providing
        // a whole attachment face inside the band. Retriangulate its interior
        // only when every coordinate of the proposed dyadic subtriangle is
        // exactly representable by binary STL. Original outer edges are retained.
        static MeshData PrepareSockets(MeshData mesh, int[] labels, int count, GradingAxis axis,
                                       double left, double right, CancellationToken token)
        {
            var available = new bool[count];
            for (int face = 0; face < labels.Length; face++)
            {
                int group = labels[face];
                if (group < 0 || available[group]) continue;
                bool inside = true;
                for (int j = 0; j < 3; j++)
                {
                    double u = GradedProfile.Coordinate(mesh.Vertices[mesh.Indices[3 * face + j]], axis);
                    if (u < left || u > right) inside = false;
                }
                available[group] = inside;
            }
            if (Array.IndexOf(available, false) < 0) return mesh;

            var additions = new List<V3>();
            var replaced = new List<int>();
            var prepared = new int[count];
            for (int f = 0; f < labels.Length; f++)
            {
                if ((f & 511) == 0) token.ThrowIfCancellationRequested();
                int group = labels[f];
                if (group < 0 || available[group] || prepared[group] >= 64) continue;
                int offset = 3 * f;
                var outer = new[] { mesh.Indices[offset], mesh.Indices[offset + 1], mesh.Indices[offset + 2] };
                V3[] inset = ExactInset(mesh.Vertices[outer[0]], mesh.Vertices[outer[1]], mesh.Vertices[outer[2]], axis, left, right);
                if (inset == null) continue;
                replaced.Add(offset);
                additions.AddRange(inset);
                prepared[group]++;
            }
            if (replaced.Count == 0) return mesh;
            var vertices = new V3[mesh.Vertices.Length + additions.Count];
            Array.Copy(mesh.Vertices, vertices, mesh.Vertices.Length);
            additions.CopyTo(vertices, mesh.Vertices.Length);
            var indices = new int[mesh.Indices.Length + 18 * replaced.Count];
            Array.Copy(mesh.Indices, indices, mesh.Indices.Length);
            int dest = mesh.Indices.Length;
            for (int i = 0; i < replaced.Count; i++)
            {
                if ((i & 511) == 0) token.ThrowIfCancellationRequested();
                int offset = replaced[i], first = mesh.Vertices.Length + 3 * i;
                for (int j = 0; j < 3; j++)
                {
                    int k = (j + 1) % 3;
                    int a = mesh.Indices[offset + j], b = mesh.Indices[offset + k];
                    indices[offset + j] = first + j;
                    indices[dest++] = a; indices[dest++] = b; indices[dest++] = first + k;
                    indices[dest++] = a; indices[dest++] = first + k; indices[dest++] = first + j;
                }
            }
            return new MeshData { Vertices = vertices, Indices = indices };
        }

        static V3[] ExactInset(V3 a, V3 b, V3 c, GradingAxis axis, double left, double right)
        {
            // With this exponent span all weighted sums (32nds followed by
            // 256ths) fit in the 53-bit double significand, so checking a
            // float round-trip genuinely proves exact coplanarity.
            if (!SafeDyadicSpan(a.X, b.X, c.X) || !SafeDyadicSpan(a.Y, b.Y, c.Y) ||
                !SafeDyadicSpan(a.Z, b.Z, c.Z)) return null;
            double ua = GradedProfile.Coordinate(a, axis), ub = GradedProfile.Coordinate(b, axis);
            double uc = GradedProfile.Coordinate(c, axis);
            double min = Math.Min(ua, Math.Min(ub, uc)), max = Math.Max(ua, Math.Max(ub, uc));
            for (int denominator = 4; denominator <= 32; denominator *= 2)
                for (int i = 1; i + 1 < denominator; i++)
                    for (int j = 1; i + j < denominator; j++)
                    {
                        int k = denominator - i - j;
                        V3 center = Scale(Sum(Scale(a, i), Sum(Scale(b, j), Scale(c, k))), 1.0 / denominator);
                        double u = GradedProfile.Coordinate(center, axis);
                        if (u <= left || u >= right) continue;
                        for (double t = .5; t >= 1.0 / 256; t *= .5)
                        {
                            if (u + t * (min - u) <= left || u + t * (max - u) >= right) continue;
                            V3 p = Mix(center, a, t), q = Mix(center, b, t), r = Mix(center, c, t);
                            if (FitsStl(p) && FitsStl(q) && FitsStl(r) &&
                                Squared(V3.Cross(V3.Minus(q, p), V3.Minus(r, p))) > 0)
                                return new[] { p, q, r };
                        }
                    }
            return null;
        }

        static bool SafeDyadicSpan(double a, double b, double c)
        {
            a = Math.Abs(a); b = Math.Abs(b); c = Math.Abs(c);
            double largest = Math.Max(a, Math.Max(b, c));
            double smallest = Math.Min(a == 0 ? largest : a,
                Math.Min(b == 0 ? largest : b, c == 0 ? largest : c));
            return largest <= 2048 * smallest;
        }

        static bool FitsStl(V3 p)
        {
            return p.X == (float)p.X && p.Y == (float)p.Y && p.Z == (float)p.Z;
        }
    }
}
