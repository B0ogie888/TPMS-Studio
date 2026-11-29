using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TpmsStudio
{
    internal sealed partial class SolidDomain
    {
        struct Bounds
        {
            internal V3 Min, Max;

            internal Bounds(V3 a, V3 b)
            {
                Min = a;
                Max = b;
            }

            internal bool Overlaps(Bounds other)
            {
                return Min.X <= other.Max.X && Max.X >= other.Min.X && Min.Y <= other.Max.Y &&
                       Max.Y >= other.Min.Y && Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;
            }
        }

        struct Facet
        {
            internal V3 A, B, C, Normal;
            internal int Axis;
            internal Bounds Box;

            internal Facet(V3 a, V3 b, V3 c)
            {
                A = a;
                B = b;
                C = c;
                Box = new Bounds(Min(Min(a, b), c), Max(Max(a, b), c));
                V3 normal = V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
                double length = Math.Sqrt(V3.Dot(normal, normal));
                Normal = new V3(normal.X / length, normal.Y / length, normal.Z / length);
                double x = Math.Abs(normal.X), y = Math.Abs(normal.Y), z = Math.Abs(normal.Z);
                Axis = x >= y && x >= z ? 0 : y >= z ? 1 : 2;
            }

            internal double PlaneDistance(V3 p)
            {
                return V3.Dot(Normal, V3.Minus(p, A));
            }

            // Signed area in the best-conditioned coordinate plane, positive on the interior side.
            internal double Side(V3 from, V3 to, V3 p)
            {
                V3 edge = V3.Minus(to, from), offset = V3.Minus(p, from);
                switch (Axis)
                {
                case 0:
                    return (edge.Y * offset.Z - edge.Z * offset.Y) * Math.Sign(Normal.X);
                case 1:
                    return (edge.Z * offset.X - edge.X * offset.Z) * Math.Sign(Normal.Y);
                default:
                    return (edge.X * offset.Y - edge.Y * offset.X) * Math.Sign(Normal.Z);
                }
            }

            internal bool ContainsProjection(V3 p)
            {
                return Side(A, B, p) >= 0 && Side(B, C, p) >= 0 && Side(C, A, p) >= 0;
            }
        }

        readonly Dictionary<int, Bounds> shellBounds = new Dictionary<int, Bounds>();

        // A leaf contains at most eight faces. Adjacent leaf-pair tests repeatedly
        // revisit these same faces, so a bounded cache replaces a Facet per input face.
        sealed class FacetCache
        {
            const int MaxSlots = 1024;
            readonly Node[] owners;
            readonly int mask;
            internal readonly Facet[] Items;

            internal FacetCache(int faceCount)
            {
                int slots = 1;
                while (slots < MaxSlots && slots * MaxLeafFaces < faceCount) slots *= 2;
                mask = slots - 1;
                // The last slot handles the case where both leaves hash to one slot.
                owners = new Node[slots + 1];
                Items = new Facet[(slots + 1) * MaxLeafFaces];
            }

            internal int Load(SolidDomain solid, Node leaf, int protectedOffset)
            {
                int slot = (leaf.Start >> 2) & mask;
                if (slot * MaxLeafFaces == protectedOffset && owners[slot] != leaf) slot = mask + 1;
                int offset = slot * MaxLeafFaces;
                if (owners[slot] != leaf)
                {
                    for (int i = leaf.Start; i < leaf.End; i++)
                    {
                        int f = solid.order[i];
                        Items[offset + i - leaf.Start] = new Facet(solid.Point(f,0), solid.Point(f,1), solid.Point(f,2));
                    }
                    owners[slot] = leaf;
                }
                return offset;
            }
        }

        void ValidateIntersections(CancellationToken token, HashSet<int> contacts)
        {
            for (int i = 0; i < order.Length; i++)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                V3 a = Point(i,0), b = Point(i,1), c = Point(i,2);
                Bounds box = new Bounds(Min(Min(a,b),c), Max(Max(a,b),c)), prior;
                if (shellBounds.TryGetValue(component[i], out prior))
                    box = new Bounds(Min(box.Min, prior.Min), Max(box.Max, prior.Max));
                shellBounds[component[i]] = box;
            }
            CheckNodePair(root, root, new FacetCache(order.Length), token, contacts);
        }

        void CheckNodePair(Node left, Node right, FacetCache cache, CancellationToken token, HashSet<int> contacts)
        {
            token.ThrowIfCancellationRequested();
            bool same = left == right;
            if (!same && !new Bounds(left.Min, left.Max).Overlaps(new Bounds(right.Min, right.Max)))
                return;
            if (left.Left == null && right.Left == null)
            {
                int leftOffset = cache.Load(this, left, -1);
                int rightOffset = same ? leftOffset : cache.Load(this, right, leftOffset);
                Facet[] facets = cache.Items;
                for (int i = left.Start; i < left.End; i++)
                    for (int j = same ? i + 1 : right.Start; j < right.End; j++)
                    {
                        int a = order[i], b = order[j];
                        int ai = leftOffset + i - left.Start, bi = rightOffset + j - right.Start;
                        if (facets[ai].Box.Overlaps(facets[bi].Box) &&
                            InvalidContact(a, b, ref facets[ai], ref facets[bi]))
                        {
                            if (contacts == null)
                                throw new InvalidDataException(
                                    "Треугольники STL пересекаются или оболочки касаются. Разделите тела или " +
                                    "объедините их булевой операцией перед импортом.");
                            contacts.Add(a);
                            contacts.Add(b);
                        }
                    }
            }
            else if (same)
            {
                CheckNodePair(left.Left, left.Left, cache, token, contacts);
                CheckNodePair(left.Right, left.Right, cache, token, contacts);
                CheckNodePair(left.Left, left.Right, cache, token, contacts);
            }
            else if (right.Left == null || (left.Left != null && left.End - left.Start >= right.End - right.Start))
            {
                CheckNodePair(left.Left, right, cache, token, contacts);
                CheckNodePair(left.Right, right, cache, token, contacts);
            }
            else
            {
                CheckNodePair(left, right.Left, cache, token, contacts);
                CheckNodePair(left, right.Right, cache, token, contacts);
            }
        }

        bool InvalidContact(int ai, int bi, ref Facet a, ref Facet b)
        {
            int shared = 0, sharedId = -1, freeA = 0, freeB = 0;
            for (int j = 0; j < 3; j++)
            {
                int id = mesh.Indices[3 * ai + j];
                if (FaceHas(bi, id))
                {
                    shared++;
                    sharedId = id;
                }
                else
                    freeA = id;
                id = mesh.Indices[3 * bi + j];
                if (!FaceHas(ai, id))
                    freeB = id;
            }
            if (shared >= 2)
            {
                if (shared == 3 || component[ai] != component[bi])
                    return true;
                if (Math.Abs(a.PlaneDistance(mesh.Vertices[freeB])) > boundaryEpsilon)
                    return false;
                // Two triangles sharing an edge can overlap only if coplanar on the same side.
                int j = 0;
                while (mesh.Indices[3 * ai + j] != freeA)
                    j++;
                V3 u = Point(ai, (j + 1) % 3), v = Point(ai, (j + 2) % 3);
                return a.Side(u, v, mesh.Vertices[freeB]) > 0;
            }
            double da = a.PlaneDistance(b.A), db = a.PlaneDistance(b.B), dc = a.PlaneDistance(b.C);
            if (PlaneSeparates(da, db, dc, shared))
                return false;
            double ea = b.PlaneDistance(a.A), eb = b.PlaneDistance(a.B), ec = b.PlaneDistance(a.C);
            if (PlaneSeparates(ea, eb, ec, shared))
                return false;
            return Pierces(b.A, b.B, da, db, ref a, sharedId) || Pierces(b.B, b.C, db, dc, ref a, sharedId) ||
                   Pierces(b.C, b.A, dc, da, ref a, sharedId) || Pierces(a.A, a.B, ea, eb, ref b, sharedId) ||
                   Pierces(a.B, a.C, eb, ec, ref b, sharedId) || Pierces(a.C, a.A, ec, ea, ref b, sharedId);
        }

        bool FaceHas(int face, int vertex)
        {
            int i = 3 * face;
            return mesh.Indices[i] == vertex || mesh.Indices[i + 1] == vertex || mesh.Indices[i + 2] == vertex;
        }

        bool PlaneSeparates(double a, double b, double c, int shared)
        {
            int above =
                (a > boundaryEpsilon ? 1 : 0) + (b > boundaryEpsilon ? 1 : 0) + (c > boundaryEpsilon ? 1 : 0);
            int below =
                (a < -boundaryEpsilon ? 1 : 0) + (b < -boundaryEpsilon ? 1 : 0) + (c < -boundaryEpsilon ? 1 : 0);
            return above == 3 - shared || below == 3 - shared;
        }

        bool Pierces(V3 p, V3 q, double dp, double dq, ref Facet f, int sharedId)
        {
            bool pOn = Math.Abs(dp) <= boundaryEpsilon, qOn = Math.Abs(dq) <= boundaryEpsilon;
            if (pOn && qOn)
            {
                // Clip the coplanar segment against all three half-planes, including their edges.
                double lo = 0, hi = 1;
                if (!ClipHalfPlane(f.Side(f.A, f.B, p), f.Side(f.A, f.B, q), ref lo, ref hi) ||
                    !ClipHalfPlane(f.Side(f.B, f.C, p), f.Side(f.B, f.C, q), ref lo, ref hi) ||
                    !ClipHalfPlane(f.Side(f.C, f.A, p), f.Side(f.C, f.A, q), ref lo, ref hi))
                    return false;
                return BeyondSharedPoint(Interpolate(p, q, lo), sharedId) ||
                       BeyondSharedPoint(Interpolate(p, q, hi), sharedId);
            }
            if (!pOn && !qOn && Math.Sign(dp) == Math.Sign(dq))
                return false;
            V3 hit = pOn ? p : qOn ? q : Interpolate(p, q, dp / (dp - dq));
            return BeyondSharedPoint(hit, sharedId) && f.ContainsProjection(hit);
        }

        static bool ClipHalfPlane(double a, double b, ref double lo, ref double hi)
        {
            if (a < 0 && b < 0)
                return false;
            if (a < 0)
                lo = Math.Max(lo, a / (a - b));
            if (b < 0)
                hi = Math.Min(hi, a / (a - b));
            return lo <= hi;
        }

        static V3 Interpolate(V3 a, V3 b, double t)
        {
            return new V3(a.X + t * (b.X - a.X), a.Y + t * (b.Y - a.Y), a.Z + t * (b.Z - a.Z));
        }

        bool BeyondSharedPoint(V3 p, int sharedId)
        {
            if (sharedId < 0)
                return true;
            V3 d = V3.Minus(p, mesh.Vertices[sharedId]);
            return V3.Dot(d, d) > boundaryEpsilon * boundaryEpsilon;
        }

        static int FirstGridIndex(double[] values, double coordinate)
        {
            int found = Array.BinarySearch(values, coordinate);
            return found < 0 ? ~found : found;
        }

        static int PastGridIndex(double[] values, double coordinate)
        {
            int found = Array.BinarySearch(values, coordinate);
            return found < 0 ? ~found : found + 1;
        }

        bool OnShell(Node n, V3 p, int shell, double squaredTolerance)
        {
            if (BoxDistance(n, p) > squaredTolerance)
                return false;
            if (n.Left != null)
                return OnShell(n.Left, p, shell, squaredTolerance) || OnShell(n.Right, p, shell, squaredTolerance);
            for (int i = n.Start; i < n.End; i++)
            {
                int face = order[i];
                if (component[face] == shell &&
                    TriangleDistance(Point(face, 0), Point(face, 1), Point(face, 2), p) <= squaredTolerance)
                    return true;
            }
            return false;
        }

        // Boundary-only samples can still enclose a grid tetrahedron. A point, edge or plane cannot.
        bool SpansVolume(List<V3> boundary)
        {
            if (boundary.Count < 4)
                return false;
            V3 start = boundary[0], line = V3.Minus(boundary[1], start), normal = new V3();
            double lineSquare = V3.Dot(line, line), normalSquare = 0,
                   toleranceSquare = boundaryEpsilon * boundaryEpsilon;
            for (int i = 2; i < boundary.Count; i++)
            {
                V3 offset = V3.Minus(boundary[i], start);
                if (normalSquare == 0)
                {
                    V3 candidate = V3.Cross(line, offset);
                    double length = V3.Dot(candidate, candidate);
                    if (length > lineSquare * toleranceSquare)
                    {
                        normal = candidate;
                        normalSquare = length;
                    }
                }
                else
                {
                    double product = V3.Dot(offset, normal);
                    if (product * product > normalSquare * toleranceSquare)
                        return true;
                }
            }
            return false;
        }

        bool GridSeesShell(int shell, Bounds b, double[] xs, double[] ys, double[] zs, CancellationToken token)
        {
            int x0 = FirstGridIndex(xs, b.Min.X - boundaryEpsilon), x1 = PastGridIndex(xs, b.Max.X + boundaryEpsilon);
            int y0 = FirstGridIndex(ys, b.Min.Y - boundaryEpsilon), y1 = PastGridIndex(ys, b.Max.Y + boundaryEpsilon);
            int z0 = FirstGridIndex(zs, b.Min.Z - boundaryEpsilon), z1 = PastGridIndex(zs, b.Max.Z + boundaryEpsilon);
            long count = (long)(x1 - x0) * (y1 - y0) * (z1 - z0);
            if (count == 0) return false;
            // Many nodes in the bounding box alone do not resolve a thin oblique shell.
            // Try the middle node first, then search for a genuine interior or boundary witness.
            if (count > 64)
            {
                V3 middle = new V3(xs[x0+(x1-x0)/2], ys[y0+(y1-y0)/2], zs[z0+(z1-z0)/2]);
                if (!OnShell(root, middle, shell, boundaryEpsilon*boundaryEpsilon) &&
                    ((Crossings(root, middle, -1) - Crossings(root, middle, shell)) & 1) != 0)
                    return true;
            }
            var boundaryPoints = new List<V3>();
            for (int z = z0; z < z1; z++)
                for (int y = y0; y < y1; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = x0; x < x1; x++)
                    {
                        V3 p = new V3(xs[x], ys[y], zs[z]);
                        if (OnShell(root, p, shell, boundaryEpsilon * boundaryEpsilon))
                        {
                            boundaryPoints.Add(p);
                            continue;
                        }
                        if (((Crossings(root, p, -1) - Crossings(root, p, shell)) & 1) != 0) return true;
                    }
                }
            return SpansVolume(boundaryPoints);
        }
    }
}
