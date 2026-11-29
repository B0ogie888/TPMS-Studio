using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TpmsStudio
{
    // Check the complete added polyhedron at the coordinates used by the binary STL.
    // Its only permitted contact with existing material is the seam at each anchor.
    internal sealed class MorphBandBridgeCheck
    {
        readonly SolidDomain material, container;
        readonly Spec spec;
        readonly GradingAxis axis;
        readonly double left, right;
        readonly CancellationToken token;
        readonly List<SolidDomain> previous = new List<SolidDomain>();
        SolidDomain lastAccepted;
        V3[] lastVertices;
        int[] lastFaces;
        internal SolidDomain Material { get { return material; } }
        internal SolidDomain Container { get { return container; } }

        internal MorphBandBridgeCheck(MeshData mesh, Spec spec, Plate plate, GradingAxis axis,
                                      double left, double right, CancellationToken token)
        {
            this.spec = spec;
            this.axis = axis;
            this.left = left;
            this.right = right;
            this.token = token;
            material = Plate.InspectOutput(mesh, token, null);
            if (plate != null) container = plate.Solid ?? Plate.InspectOutput(plate.BoundaryMesh, token, null);
        }

        internal bool Accept(V3[] vertices, int[] faces, int baseFaceA, int baseFaceB)
        {
            token.ThrowIfCancellationRequested();
            lastAccepted = null;
            var addition = new MeshData { Vertices = vertices, Indices = faces };
            foreach (V3 p in vertices)
            {
                double u = GradedProfile.Coordinate(p, axis);
                if (u < left || u > right || p.X < spec.XMin || p.X > spec.XMax ||
                    p.Y < spec.YMin || p.Y > spec.YMax || p.Z < spec.ZMin || p.Z > spec.ZMax) return false;
            }
            if (container != null && (!container.Contains(vertices[0]) || container.BridgeContact(addition, -1, -1)))
                return false;
            if (material.BridgeContact(addition, baseFaceA, baseFaceB)) return false;
            foreach (var prior in previous)
                if (prior.BridgeContact(addition, -1, -1) || prior.Contains(vertices[0])) return false;

            SolidDomain closed;
            try { closed = Plate.InspectOutput(addition, token, null); }
            catch (InvalidDataException) { return false; }
            if ((container != null && container.HasShellInside(closed)) || material.HasShellInside(closed)) return false;
            foreach (var prior in previous)
                if (prior.HasShellInside(closed)) return false;
            lastAccepted = closed;
            lastVertices = vertices;
            lastFaces = faces;
            return true;
        }

        internal void Record(V3[] vertices, int[] faces)
        {
            if (lastAccepted == null || vertices != lastVertices || faces != lastFaces)
                throw new InvalidOperationException("Перемычку необходимо проверить перед добавлением.");
            previous.Add(lastAccepted);
            lastAccepted = null;
        }
    }

    internal sealed partial class SolidDomain
    {
        // A closed cavity entirely enclosed in an addition has no intersecting
        // surface triangles. Test one vertex per enclosed boundary shell as well.
        internal bool HasShellInside(SolidDomain addition)
        {
            foreach (var shell in shellBounds)
            {
                var box = shell.Value;
                if (box.Min.X >= addition.Minimum.X && box.Min.Y >= addition.Minimum.Y && box.Min.Z >= addition.Minimum.Z &&
                    box.Max.X <= addition.Maximum.X && box.Max.Y <= addition.Maximum.Y && box.Max.Z <= addition.Maximum.Z &&
                    addition.Contains(Point(shell.Key, 0))) return true;
            }
            return false;
        }

        internal bool BridgeContact(MeshData addition, int baseA, int baseB)
        {
            int[] anchors = null;
            if (baseA >= 0)
            {
                anchors = new int[6];
                Array.Copy(mesh.Indices, baseA * 3, anchors, 0, 3);
                Array.Copy(mesh.Indices, baseB * 3, anchors, 3, 3);
            }
            int firstCap = 0, secondCap = 0;
            for (int i = 0; i < addition.Indices.Length; i += 3)
            {
                V3 a = addition.Vertices[addition.Indices[i]], b = addition.Vertices[addition.Indices[i + 1]],
                   c = addition.Vertices[addition.Indices[i + 2]];
                var normal = V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
                if (!(V3.Dot(normal, normal) > 0)) return true;
                var triangle = new Facet(a, b, c);
                if (BridgeContact(root, ref triangle, anchors, baseA, baseB, ref firstCap, ref secondCap)) return true;
            }
            return anchors != null && (firstCap != 1 || secondCap != 1);
        }

        bool BridgeContact(Node node, ref Facet added, int[] anchors, int baseA, int baseB,
                           ref int firstCap, ref int secondCap)
        {
            if (!added.Box.Overlaps(new Bounds(node.Min, node.Max))) return false;
            if (node.Left != null)
                return BridgeContact(node.Left, ref added, anchors, baseA, baseB, ref firstCap, ref secondCap) ||
                       BridgeContact(node.Right, ref added, anchors, baseA, baseB, ref firstCap, ref secondCap);
            for (int i = node.Start; i < node.End; i++)
            {
                int face = order[i];
                var other = new Facet(Point(face, 0), Point(face, 1), Point(face, 2));
                if (!added.Box.Overlaps(other.Box)) continue;
                int shared = 0, sharedId = -1;
                V3 freePoint = new V3(), edgeA = new V3(), edgeB = new V3();
                for (int j = 0; j < 3; j++)
                {
                    int vertex = mesh.Indices[3 * face + j];
                    V3 p = mesh.Vertices[vertex];
                    if (anchors != null && Array.IndexOf(anchors, vertex) >= 0 &&
                        (SamePoint(p, added.A) || SamePoint(p, added.B) || SamePoint(p, added.C)))
                    {
                        if (shared == 0) edgeA = p;
                        else edgeB = p;
                        shared++;
                        sharedId = vertex;
                    }
                    else freePoint = p;
                }
                if (shared == 3)
                {
                    if (face == baseA) firstCap++;
                    else if (face == baseB) secondCap++;
                    else return true;
                    // The attached volume must extend out from the material.
                    if (V3.Dot(added.Normal, other.Normal) >= 0) return true;
                    continue;
                }
                if (shared == 2)
                {
                    if (Math.Abs(added.PlaneDistance(freePoint)) > boundaryEpsilon) continue;
                    V3 third = !SamePoint(added.A, edgeA) && !SamePoint(added.A, edgeB) ? added.A :
                               !SamePoint(added.B, edgeA) && !SamePoint(added.B, edgeB) ? added.B : added.C;
                    if (added.Side(edgeA, edgeB, freePoint) * added.Side(edgeA, edgeB, third) >= 0) return true;
                    continue;
                }
                double a = other.PlaneDistance(added.A), b = other.PlaneDistance(added.B), c = other.PlaneDistance(added.C);
                if (PlaneSeparates(a,b,c,shared)) continue;
                double d = added.PlaneDistance(other.A), e = added.PlaneDistance(other.B), f = added.PlaneDistance(other.C);
                if (PlaneSeparates(d,e,f,shared)) continue;
                if (Pierces(added.A,added.B,a,b,ref other,sharedId) || Pierces(added.B,added.C,b,c,ref other,sharedId) ||
                    Pierces(added.C,added.A,c,a,ref other,sharedId) || Pierces(other.A,other.B,d,e,ref added,sharedId) ||
                    Pierces(other.B,other.C,e,f,ref added,sharedId) || Pierces(other.C,other.A,f,d,ref added,sharedId)) return true;
            }
            return false;
        }

        static bool SamePoint(V3 a, V3 b) { return a.X == b.X && a.Y == b.Y && a.Z == b.Z; }
    }
}
