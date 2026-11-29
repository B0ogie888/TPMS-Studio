using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    internal static class StlForSlicer
    {
        // Cura first rounds each coordinate to a micrometre, then merges vertices up to
        // 30 micrometres apart. The rounding can shorten a distance by up to sqrt(3) µm.
        internal const double ShortEdgeMm = .032;
        const double MinimumNormalCosine = .906307787; // cos(25°).

        internal static MeshData Prepare(MeshData source, Spec region, Plate host, CancellationToken token)
        {
            // InspectOutput works in STL precision and reconstructs shared vertex IDs in
            // face order. The editor can keep displaying the original mesh during export.
            SolidDomain original = Plate.InspectOutput(source, token, null);
            var contractions = new Contractions(original.CopyMesh());
            MeshData candidate = contractions.Run(token);
            SolidDomain verified = Plate.InspectOutput(candidate, token, null);
            int[] topology = original.ShellEulerNumbers(token);
            if (!topology.SequenceEqual(verified.ShellEulerNumbers(token)))
                throw new InvalidDataException("При подготовке STL для слайсера изменилась топология поверхности.");
            MeshData finished = SlicerWallFairing.Prepare(verified.CopyMesh(), region, host, token);
            var risk = SlicerWeldCheck.Find(finished, token);
            if (risk.Count == 0) return finished;
            // Keep file-order vertex IDs associated with the detected fans.
            // The isolated buffers also keep a verified fallback for narrow parts.
            var working = new MeshData { Vertices = (V3[])finished.Vertices.Clone(),
                Indices = (int[])finished.Indices.Clone() };
            MeshData repaired = new Contractions(working, risk).Run(token);
            if (repaired.Indices.Length == finished.Indices.Length) return finished;
            try
            {
                SolidDomain checkedRepair = Plate.InspectOutput(repaired, token, null);
                if (!topology.SequenceEqual(checkedRepair.ShellEulerNumbers(token))) return finished;
                MeshData result = checkedRepair.CopyMesh();
                // Quantization can merge a different pair after a contraction.
                // Publish this additional pass only if all sampled fans are clean.
                return SlicerWeldCheck.Find(result, token).Count == 0 ? result : finished;
            }
            catch (InvalidDataException) { return finished; }
        }

        struct Edge
        {
            internal int A, B;
            internal double LengthSquared;
        }

        struct Plane
        {
            internal V3 Normal, Origin;
        }

        sealed class Contractions
        {
            readonly V3[] points;
            readonly int[] triangles;
            readonly List<int>[] incident;
            readonly HashSet<int> neighborsA = new HashSet<int>();
            readonly HashSet<int> neighborsB = new HashSet<int>();
            readonly List<Plane> patch = new List<Plane>();
            readonly HashSet<int> weldRisk;
            readonly double normalCosine;

            internal Contractions(MeshData mesh, HashSet<int> weldRisk = null)
            {
                this.weldRisk = weldRisk;
                // Only a detected fan may accept a turn of up to 45 degrees.
                // It still passes the link, inward-plane, and float32 checks.
                normalCosine = weldRisk == null ? MinimumNormalCosine : Math.Sqrt(.5);
                points = mesh.Vertices;
                triangles = mesh.Indices;
                incident = new List<int>[points.Length];
                for (int i = 0; i < triangles.Length; i++)
                {
                    int vertex = triangles[i];
                    if (incident[vertex] == null) incident[vertex] = new List<int>(8);
                    incident[vertex].Add(i / 3);
                }
            }

            static double LengthSquared(V3 vector) { return V3.Dot(vector, vector); }

            static V3 Offset(V3 point, V3 direction, double amount)
            {
                return new V3(point.X + direction.X * amount, point.Y + direction.Y * amount,
                    point.Z + direction.Z * amount);
            }

            static V3 Normal(V3 a, V3 b, V3 c)
            {
                return V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
            }

            internal MeshData Run(CancellationToken token)
            {
                // Each pass can introduce short edges in the vicinity of a completed contraction.
                // A bounded number of passes keeps dense meshes interactive. Any remaining short
                // edges stay intact when the local geometry cannot support a contraction.
                for (int pass = 0; pass < 16; pass++)
                {
                    List<Edge> edges = ShortEdges(token);
                    bool changed = false;
                    for (int i = 0; i < edges.Count; i++)
                    {
                        if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                        if (TryCollapse(edges[i].A, edges[i].B)) changed = true;
                    }
                    if (!changed) break;
                }

                var kept = new List<int>(triangles.Length);
                for (int i = 0; i < triangles.Length; i += 3)
                {
                    if (triangles[i] < 0) continue;
                    kept.Add(triangles[i]);
                    kept.Add(triangles[i + 1]);
                    kept.Add(triangles[i + 2]);
                }
                return new MeshData { Vertices = points, Indices = kept.ToArray() };
            }

            List<Edge> ShortEdges(CancellationToken token)
            {
                var result = new List<Edge>();
                for (int i = 0; i < triangles.Length; i += 3)
                {
                    if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (triangles[i] < 0) continue;
                    for (int k = 0; k < 3; k++)
                    {
                        int a = triangles[i + k], b = triangles[i + (k + 1) % 3];
                        // The other incident triangle contains the reverse direction.
                        if (a >= b) continue;
                        if (weldRisk != null && !weldRisk.Contains(a) && !weldRisk.Contains(b)) continue;
                        double square = LengthSquared(V3.Minus(points[b], points[a]));
                        if (square < ShortEdgeMm * ShortEdgeMm)
                            result.Add(new Edge { A = a, B = b, LengthSquared = square });
                    }
                }
                result.Sort(delegate(Edge left, Edge right) {
                    int order = left.LengthSquared.CompareTo(right.LengthSquared);
                    if (order == 0) order = left.A.CompareTo(right.A);
                    return order == 0 ? left.B.CompareTo(right.B) : order;
                });
                return result;
            }

            void GetNeighbors(int vertex, HashSet<int> neighbors)
            {
                neighbors.Clear();
                foreach (int face in incident[vertex])
                    for (int i = 3 * face; i < 3 * face + 3; i++)
                        if (triangles[i] != vertex) neighbors.Add(triangles[i]);
            }

            bool TryCollapse(int a, int b)
            {
                if (incident[a].Count < 3 || incident[b].Count < 3) return false;
                V3 edge = V3.Minus(points[b], points[a]);
                double square = LengthSquared(edge);
                if (square >= ShortEdgeMm * ShortEdgeMm) return false;

                GetNeighbors(a, neighborsA);
                GetNeighbors(b, neighborsB);
                if (!neighborsA.Contains(b)) return false;
                // The link of a closed manifold edge has exactly the two opposite vertices.
                // On a tetrahedron the shared link also contains an edge: collapsing it would
                // leave two coincident triangles.
                if (neighborsA.Count == 3 && neighborsB.Count == 3) return false;
                neighborsA.IntersectWith(neighborsB);
                if (neighborsA.Count != 2) return false;

                V3 target = Offset(points[a], edge, .5);
                if (!FindInteriorTarget(a, b, square, ref target)) return false;
                if (!FacesStayOriented(a, b, target) || !FacesStayOriented(b, a, target)) return false;

                points[a] = target;
                foreach (int face in incident[b])
                {
                    int start = 3 * face, slot = 0;
                    while (triangles[start + slot] != b) slot++;
                    int next = triangles[start + (slot + 1) % 3], last = triangles[start + (slot + 2) % 3];
                    if (next == a || last == a)
                    {
                        incident[a].Remove(face);
                        incident[next == a ? last : next].Remove(face);
                        triangles[start] = -1;
                    }
                    else
                    {
                        triangles[start + slot] = a;
                        incident[a].Add(face);
                    }
                }
                incident[b].Clear();
                return true;
            }

            bool FindInteriorTarget(int a, int b, double square, ref V3 target)
            {
                patch.Clear();
                AddPlanes(a, -1);
                AddPlanes(b, a);
                // Project the edge midpoint onto the material side of every original patch
                // face. Each triangle swept by this move then lies inside its old supporting
                // plane. Reserve float32 precision and check again in actual STL coordinates.
                double scale = Math.Max(1, Math.Max(Math.Abs(target.X), Math.Max(Math.Abs(target.Y), Math.Abs(target.Z))));
                double guard = 3e-7 * scale;
                for (int pass = 0; pass < 30; pass++)
                {
                    bool inside = true;
                    foreach (Plane plane in patch)
                    {
                        double excess = V3.Dot(V3.Minus(target, plane.Origin), plane.Normal) + guard;
                        if (excess <= 0) continue;
                        target = Offset(target, plane.Normal, -excess);
                        inside = false;
                    }
                    if (inside) break;
                }

                target = new V3((float)target.X, (float)target.Y, (float)target.Z);
                double maxMovementSquared = 2 * square + 1e-9;
                if (LengthSquared(V3.Minus(points[a], target)) > maxMovementSquared ||
                    LengthSquared(V3.Minus(points[b], target)) > maxMovementSquared) return false;
                foreach (Plane plane in patch)
                    if (V3.Dot(V3.Minus(target, plane.Origin), plane.Normal) > 1e-13) return false;
                return true;
            }

            void AddPlanes(int vertex, int skipVertex)
            {
                foreach (int face in incident[vertex])
                {
                    int a = triangles[3 * face], b = triangles[3 * face + 1], c = triangles[3 * face + 2];
                    if (a == skipVertex || b == skipVertex || c == skipVertex) continue;
                    V3 normal = Normal(points[a], points[b], points[c]);
                    patch.Add(new Plane { Normal = Offset(new V3(), normal, 1 / Math.Sqrt(LengthSquared(normal))),
                        Origin = points[vertex] });
                }
            }

            bool FacesStayOriented(int vertex, int removedEdgeNeighbor, V3 target)
            {
                foreach (int face in incident[vertex])
                {
                    int a = triangles[3 * face], b = triangles[3 * face + 1], c = triangles[3 * face + 2];
                    if (a == removedEdgeNeighbor || b == removedEdgeNeighbor || c == removedEdgeNeighbor) continue;
                    V3 previous = Normal(points[a], points[b], points[c]);
                    V3 next = Normal(a == vertex ? target : points[a], b == vertex ? target : points[b],
                        c == vertex ? target : points[c]);
                    if (V3.Dot(previous, next) <= normalCosine * Math.Sqrt(LengthSquared(previous) * LengthSquared(next)))
                        return false;
                }
                return true;
            }
        }
    }
}
