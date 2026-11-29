using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    public static partial class Geometry
    {
        // The mesher stores float32 coordinates. Inspect only final clipped solids, after thickness calibration.
        // Keep the original buffers until the entire candidate has passed the same checks as an imported STL.
        internal static bool PrepareSolidOutput(MeshData mesh, CancellationToken token)
        {
            if (!mesh.PendingSolidCheck) return false;
            lock (mesh)
            {
                if (!mesh.PendingSolidCheck) return false;
                token.ThrowIfCancellationRequested();
                try
                {
                    var contacts = new HashSet<int>();
                    SolidDomain original = Plate.InspectOutput(mesh, token, contacts);
                    bool changed = contacts.Count != 0;
                    if (changed)
                    {
                        MeshData candidate = SolidOutputRepair.Contract(original.CopyMesh(), contacts, token);
                        if (candidate == null) throw new InvalidDataException("В месте пересечения нет безопасного короткого ребра.");
                        SolidDomain verified = Plate.InspectOutput(candidate, token, null);
                        if (!original.ShellEulerNumbers(token).SequenceEqual(verified.ShellEulerNumbers(token)))
                            throw new InvalidDataException("Изменилась топология границы.");
                        var result = verified.CopyMesh();
                        token.ThrowIfCancellationRequested();
                        mesh.Vertices = result.Vertices;
                        mesh.Indices = result.Indices;
                    }
                    mesh.PendingSolidCheck = false;
                    return changed;
                }
                catch (InvalidDataException error)
                {
                    throw new ArgumentException("Проверка готовой сетки после округления в STL не пройдена. " +
                        "Измените детализацию или параметры решётки. " + error.Message, error);
                }
            }
        }
    }

    internal sealed partial class SolidDomain
    {
        // For a closed triangulated surface E = 3F/2, hence 2*Euler = 2V-F.
        internal int[] ShellEulerNumbers(CancellationToken token)
        {
            var seen = new bool[mesh.Vertices.Length];
            var euler = new Dictionary<int, int>();
            for (int face = 0; face < component.Length; face++)
            {
                if ((face & 2047) == 0) token.ThrowIfCancellationRequested();
                int shell = component[face], value;
                euler.TryGetValue(shell, out value);
                for (int k = 0; k < 3; k++)
                {
                    int vertex = mesh.Indices[3 * face + k];
                    if (!seen[vertex]) { value += 2; seen[vertex] = true; }
                }
                euler[shell] = value - 1;
            }
            return euler.Values.OrderBy(value => value).ToArray();
        }
    }

    internal static class SolidOutputRepair
    {
        struct Edge
        {
            internal int A, B;
            internal double SquaredLength;
        }

        internal static MeshData Contract(MeshData mesh, HashSet<int> contacts, CancellationToken token)
        {
            var unique = new HashSet<long>(EdgeKeyComparer.Instance);
            var candidates = new List<Edge>();
            var incident = new Dictionary<int, List<int>>();
            foreach (int face in contacts)
            {
                token.ThrowIfCancellationRequested();
                for (int k = 0; k < 3; k++)
                {
                    int p = mesh.Indices[3*face+k], q = mesh.Indices[3*face+(k+1)%3];
                    int a = Math.Min(p, q), b = Math.Max(p, q);
                    V3 u = mesh.Vertices[a], v = mesh.Vertices[b], d = V3.Minus(u, v);
                    double square = V3.Dot(d, d);
                    double tolerance = 8 * 1.1920928955078125e-7 * Math.Max(CoordinateScale(u), CoordinateScale(v));
                    if (square > tolerance*tolerance || !unique.Add(((long)a << 32) | (uint)b)) continue;
                    candidates.Add(new Edge { A = a, B = b, SquaredLength = square });
                    if (!incident.ContainsKey(a)) incident.Add(a, new List<int>());
                    if (!incident.ContainsKey(b)) incident.Add(b, new List<int>());
                }
            }
            if (candidates.Count == 0) return null;
            candidates.Sort((a,b) => {
                int order = a.SquaredLength.CompareTo(b.SquaredLength);
                if (order != 0) return order;
                return a.A != b.A ? a.A.CompareTo(b.A) : a.B.CompareTo(b.B);
            });
            int[] faces = mesh.Indices;
            for (int i = 0; i < faces.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                List<int> list;
                if (incident.TryGetValue(faces[i], out list)) list.Add(i - i%3);
            }

            var used = new HashSet<int>();
            int removed = 0;
            foreach (var edge in candidates)
            {
                token.ThrowIfCancellationRequested();
                int a = edge.A, b = edge.B;
                // Disjoint contractions bound every point displacement by the original edge length.
                if (used.Contains(a) || used.Contains(b)) continue;
                if (!CanContract(mesh, a, b, incident[a], incident[b])) continue;
                if (!KeepsNormals(mesh, a, b, incident[b]))
                {
                    if (!KeepsNormals(mesh, b, a, incident[a])) continue;
                    int swap = a; a = b; b = swap;
                }
                foreach (int face in incident[b])
                {
                    if (faces[face] < 0) continue;
                    if (HasVertex(faces, face, a)) { faces[face] = -1; removed++; continue; }
                    for (int k = 0; k < 3; k++) if (faces[face+k] == b) faces[face+k] = a;
                }
                used.Add(a); used.Add(b);
            }
            if (removed == 0) return null;
            var compact = new int[faces.Length-3*removed];
            int at = 0;
            for (int face = 0; face < faces.Length; face += 3)
            {
                if ((face & 8191) == 0) token.ThrowIfCancellationRequested();
                if (faces[face] < 0) continue;
                compact[at++] = faces[face]; compact[at++] = faces[face+1]; compact[at++] = faces[face+2];
            }
            return new MeshData { Vertices = mesh.Vertices, Indices = compact };
        }

        static double CoordinateScale(V3 p)
        {
            return Math.Max(Math.Abs(p.X), Math.Max(Math.Abs(p.Y), Math.Abs(p.Z)));
        }

        static bool HasVertex(int[] faces, int i, int id)
        {
            return faces[i] == id || faces[i+1] == id || faces[i+2] == id;
        }

        static HashSet<int> Neighbors(int[] faces, List<int> star, int a, int b)
        {
            var result = new HashSet<int>();
            foreach (int face in star)
            {
                if (faces[face] < 0) continue;
                for (int k = 0; k < 3; k++)
                {
                    int id = faces[face+k];
                    if (id != a && id != b) result.Add(id);
                }
            }
            return result;
        }

        static bool CanContract(MeshData mesh, int a, int b, List<int> left, List<int> right)
        {
            int[] faces = mesh.Indices;
            if (left.Count(i => faces[i] >= 0 && HasVertex(faces,i,b)) != 2) return false;
            var common = Neighbors(faces, left, a, b);
            common.IntersectWith(Neighbors(faces, right, a, b));
            if (common.Count != 2) return false;
            // The links may meet only at the two opposite vertices, not along a third edge (tetrahedron).
            int[] opposite = common.ToArray();
            Func<int,bool> spansBoth = i => faces[i] >= 0 && HasVertex(faces,i,opposite[0]) && HasVertex(faces,i,opposite[1]);
            return !(left.Any(spansBoth) && right.Any(spansBoth));
        }

        static bool KeepsNormals(MeshData mesh, int keep, int lose, List<int> star)
        {
            foreach (int face in star)
            {
                int[] f = mesh.Indices;
                if (f[face] < 0 || HasVertex(f,face,keep)) continue;
                int k = f[face] == lose ? 0 : f[face+1] == lose ? 1 : 2;
                V3 a = mesh.Vertices[f[face+(k+1)%3]], b = mesh.Vertices[f[face+(k+2)%3]];
                V3 edge = V3.Minus(b,a);
                V3 before = V3.Cross(edge,V3.Minus(mesh.Vertices[lose],a));
                V3 after = V3.Cross(edge,V3.Minus(mesh.Vertices[keep],a));
                if (V3.Dot(before,after) <= 0) return false;
            }
            return true;
        }
    }
}
