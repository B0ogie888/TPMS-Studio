using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        internal static int[] BandFaces(MeshData mesh, GradingAxis axis, double left, double right,
                                        CancellationToken token, out int count)
        {
            int faces = mesh.Indices.Length / 3;
            var parents = new int[faces];
            var open = new Dictionary<long, int>(EdgeKeyComparer.Instance);
            var coordinate = new double[mesh.Vertices.Length];
            for (int i = 0; i < coordinate.Length; i++)
                coordinate[i] = GradedProfile.Coordinate(mesh.Vertices[i], axis);
            for (int f = 0; f < faces; f++)
            {
                if ((f & 4095) == 0)
                    token.ThrowIfCancellationRequested();
                int index = f * 3;
                int a = mesh.Indices[index], b = mesh.Indices[index + 1], c = mesh.Indices[index + 2];
                if (Math.Max(coordinate[a], Math.Max(coordinate[b], coordinate[c])) <= left ||
                    Math.Min(coordinate[a], Math.Min(coordinate[b], coordinate[c])) >= right)
                {
                    parents[f] = -1;
                    continue;
                }
                parents[f] = f;
                for (int j = 0; j < 3; j++)
                {
                    int u = mesh.Indices[index + j], v = mesh.Indices[index + (j + 1) % 3];
                    if (Math.Max(coordinate[u], coordinate[v]) <= left ||
                        Math.Min(coordinate[u], coordinate[v]) >= right)
                        continue;
                    long edge = ((long)Math.Min(u, v) << 32) | (uint)Math.Max(u, v);
                    int neighbor;
                    if (open.TryGetValue(edge, out neighbor))
                    {
                        Union(parents, f, neighbor);
                        open.Remove(edge);
                    }
                    else
                        open.Add(edge, f);
                }
            }
            MergeBandInterior(mesh, axis, left, right, coordinate, parents, token);
            var groups = new Dictionary<int, int>();
            var labels = new int[faces];
            for (int f = 0; f < faces; f++)
            {
                if (parents[f] < 0)
                {
                    labels[f] = -1;
                    continue;
                }
                int root = Find(parents, f);
                int group;
                if (!groups.TryGetValue(root, out group))
                {
                    group = groups.Count;
                    groups.Add(root, group);
                }
                labels[f] = group;
            }
            count = groups.Count;
            return labels;
        }

        static int Find(int[] parents, int i)
        {
            while (parents[i] != i)
            {
                parents[i] = parents[parents[i]];
                i = parents[i];
            }
            return i;
        }

        static void Union(int[] parents, int a, int b)
        {
            int ra = Find(parents, a), rb = Find(parents, b);
            if (ra != rb)
                parents[Math.Max(ra, rb)] = Math.Min(ra, rb);
        }
    }
}
