using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal static class SolidMeshPrecision
    {
        sealed class Coordinates : IEqualityComparer<V3>
        {
            public bool Equals(V3 a, V3 b)
            {
                return a.X == b.X && a.Y == b.Y && a.Z == b.Z;
            }
            public int GetHashCode(V3 p)
            {
                unchecked
                {
                    return (p.X.GetHashCode() * 397 ^ p.Y.GetHashCode()) * 397 ^ p.Z.GetHashCode();
                }
            }
        }

        // Group half-edges by their smaller endpoint. For every neighbor there
        // must be exactly two entries with opposite direction, including when
        // an invalid third/fourth incidence arrives far later in STL order.
        internal enum EdgeProblem { None, Open, NonManifold }

        internal static EdgeProblem CheckEdges(int[] faces, int vertices, CancellationToken token)
        {
            var offsets = new int[vertices + 1];
            for (int i = 0; i < faces.Length; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                for (int j = 0; j < 3; j++)
                {
                    int a = faces[i + j], b = faces[i + (j + 1) % 3];
                    if (a == b) return EdgeProblem.NonManifold;
                    offsets[Math.Min(a, b)]++;
                }
            }
            int end = 0;
            for (int i = 0; i < vertices; i++)
            {
                end += offsets[i];
                offsets[i] = end;
            }
            offsets[vertices] = end;
            var neighbors = new int[end];
            for (int i = 0; i < faces.Length; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                for (int j = 0; j < 3; j++)
                {
                    int a = faces[i + j], b = faces[i + (j + 1) % 3];
                    int key = unchecked((Math.Max(a, b) << 1) | (a < b ? 0 : 1));
                    neighbors[--offsets[Math.Min(a, b)]] = key;
                }
            }
            bool open = false;
            for (int v = 0; v < vertices; v++)
            {
                if ((v & 2047) == 0) token.ThrowIfCancellationRequested();
                int first = offsets[v], last = offsets[v + 1];
                if (last - first > 1) Array.Sort(neighbors, first, last - first);
                for (int j = first; j < last;)
                {
                    int forward = neighbors[j++] & ~1;
                    if (j == last || (neighbors[j] & ~1) != forward) { open = true; continue; }
                    if (neighbors[j - 1] != forward || neighbors[j++] != (forward | 1) ||
                        (j < last && (neighbors[j] & ~1) == forward))
                        return EdgeProblem.NonManifold;
                }
            }
            return open ? EdgeProblem.Open : EdgeProblem.None;
        }

        // In a mesh with unique coordinates the existing buffers already have
        // the correct numbering. Only allocate a replacement after a merger.
        static int[] WeldMap(V3[] original, CancellationToken token, out V3[] vertices,
                             out Dictionary<int, Dictionary<int, int>> links)
        {
            var ids = new Dictionary<V3, int>(original.Length, new Coordinates());
            int[] remap = null;
            List<V3> welded = null;
            links = null;
            for (int i = 0; i < original.Length; i++)
            {
                if ((i & 8191) == 0)
                    token.ThrowIfCancellationRequested();
                int id;
                if (ids.TryGetValue(original[i], out id))
                {
                    if (remap == null)
                    {
                        remap = new int[original.Length];
                        welded = new List<V3>(original.Length);
                        links = new Dictionary<int, Dictionary<int, int>>();
                        for (int j = 0; j < i; j++)
                        {
                            welded.Add(original[j]);
                            remap[j] = j;
                        }
                    }
                    if (!links.ContainsKey(id))
                        links.Add(id, new Dictionary<int, int>());
                }
                else
                {
                    id = welded == null ? i : welded.Count;
                    if (welded != null) welded.Add(original[i]);
                    ids.Add(original[i], id);
                }
                if (remap != null) remap[i] = id;
            }
            vertices = welded == null ? original : welded.ToArray();
            return remap;
        }

        internal static bool TryWeld(ref MeshData mesh, CancellationToken token)
        {
            V3[] vertices;
            Dictionary<int, Dictionary<int, int>> links;
            int[] remap = WeldMap(mesh.Vertices, token, out vertices, out links);
            if (remap == null)
                return CheckEdges(mesh.Indices, vertices.Length, token) == EdgeProblem.None;
            var result = new int[mesh.Indices.Length];
            for (int i = 0; i < result.Length; i += 3)
            {
                if ((i & 8191) == 0)
                    token.ThrowIfCancellationRequested();
                for (int j = 0; j < 3; j++)
                    result[i + j] = remap[mesh.Indices[i + j]];
                for (int j = 0; j < 3; j++)
                {
                    int a = result[i + j], b = result[i + (j + 1) % 3], c = result[i + (j + 2) % 3];
                    Dictionary<int, int> link;
                    if (links.TryGetValue(a, out link))
                    {
                        if (link.ContainsKey(b))
                            return false;
                        link.Add(b, c);
                    }
                }
            }
            if (CheckEdges(result, vertices.Length, token) != EdgeProblem.None) return false;
            foreach (var link in links.Values)
            {
                if (link.Count == 0)
                    continue;
                if (link.Count < 3)
                    return false;
                int start = 0;
                foreach (int key in link.Keys)
                {
                    start = key;
                    break;
                }
                int next = start, count = 0;
                do
                {
                    if (!link.TryGetValue(next, out next) || ++count > link.Count)
                        return false;
                } while (next != start);
                if (count != link.Count)
                    return false;
            }
            mesh = new MeshData { Vertices = vertices, Indices = result, Refinement = mesh.Refinement };
            return true;
        }
    }
}
