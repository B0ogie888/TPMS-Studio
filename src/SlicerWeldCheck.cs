using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // Detect a fan that becomes coplanar or disconnected when the slicer
    // buckets rotated STL coordinates and welds vertices within 30 micrometres.
    internal sealed class SlicerWeldCheck
    {
        readonly MeshData mesh;
        readonly CancellationToken cancel;
        readonly int[] visit, next, welded, secondCorner;
        readonly V3[] microns;
        readonly bool[] merged;
        readonly Dictionary<int, int> buckets = new Dictionary<int, int>();
        readonly Dictionary<long, int> firstCorner = new Dictionary<long, int>(EdgeKeyComparer.Instance);
        readonly Dictionary<long, List<int>> multiple = new Dictionary<long, List<int>>(EdgeKeyComparer.Instance);
        readonly HashSet<int> risk = new HashSet<int>();

        SlicerWeldCheck(MeshData input, CancellationToken token)
        {
            mesh = input;
            cancel = token;
            int n = input.Vertices.Length;
            next = new int[n];
            welded = new int[n];
            microns = new V3[n];
            merged = new bool[n];
            secondCorner = new int[input.Indices.Length];
            // The STL reader encounters vertices in face order. If more than
            // one prior point fits the weld tolerance, earliest insertion wins.
            var order = new List<int>(n);
            foreach (int v in input.Indices)
                if (!merged[v]) { order.Add(v); merged[v] = true; }
            visit = order.ToArray();
        }

        internal static HashSet<int> Find(MeshData mesh, CancellationToken token)
        {
            var check = new SlicerWeldCheck(mesh, token);
            // Sample 24 in-plane build orientations. Other angles and other
            // slicers can have different rounding or welding behavior.
            for (int angle = 0; angle < 360; angle += 15)
            {
                token.ThrowIfCancellationRequested();
                if (check.Weld(angle)) check.InspectFans();
            }
            return check.risk;
        }

        static int Microns(double mm)
        {
            return (int)Math.Round(1000 * mm, MidpointRounding.AwayFromZero);
        }

        bool Weld(int angle)
        {
            buckets.Clear();
            Array.Clear(merged, 0, merged.Length);
            bool changed = false;
            double c = Math.Round(Math.Cos(angle * Math.PI / 180), 12);
            double s = Math.Round(Math.Sin(angle * Math.PI / 180), 12);
            for (int i = 0; i < visit.Length; i++)
            {
                if ((i & 4095) == 0) cancel.ThrowIfCancellationRequested();
                int vertex = visit[i];
                V3 original = mesh.Vertices[vertex];
                V3 p = new V3((float)original.X, (float)original.Y, (float)original.Z);
                int x = Microns(c * p.X + s * p.Y), y = Microns(-s * p.X + c * p.Y), z = Microns(p.Z);
                int bucket = unchecked(((x + 15) / 30) ^ (((y + 15) / 30) << 10) ^ (((z + 15) / 30) << 20));
                V3 position = microns[vertex] = new V3(x, y, z);
                int head;
                if (!buckets.TryGetValue(bucket, out head)) head = -1;
                int representative = vertex;
                for (int v = head; v >= 0; v = next[v])
                {
                    V3 gap = V3.Minus(position, microns[v]);
                    if (V3.Dot(gap, gap) <= 30 * 30) representative = v;
                }
                welded[vertex] = representative;
                if (representative == vertex)
                {
                    next[vertex] = head;
                    buckets[bucket] = vertex;
                }
                else
                {
                    changed = true;
                    merged[representative] = true;
                }
            }
            return changed;
        }

        void InspectFans()
        {
            firstCorner.Clear();
            multiple.Clear();
            int[] t = mesh.Indices;
            for (int i = 0; i < t.Length; i += 3)
            {
                if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                int a = welded[t[i]], b = welded[t[i + 1]], c = welded[t[i + 2]];
                if (a == b || a == c || b == c) continue;
                // All unchanged edges still have exactly their two original
                // incident faces. Build the incidence map for affected edges only.
                if (merged[a] || merged[b]) AddEdge(a, b, i + 2);
                if (merged[b] || merged[c]) AddEdge(b, c, i);
                if (merged[c] || merged[a]) AddEdge(c, a, i + 1);
            }
            foreach (var e in firstCorner)
                if (e.Value >= 0) Mark(e.Value);
            foreach (var e in multiple)
            {
                if (e.Value.Count % 2 != 0 || HasCoplanarPair(e.Key, e.Value))
                    foreach (int corner in e.Value) Mark(corner);
            }
        }

        // Opposite corners identify both a face and its third vertex. A
        // complemented first corner records that the second face was found.
        void AddEdge(int a, int b, int corner)
        {
            long edge = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
            int first;
            if (!firstCorner.TryGetValue(edge, out first)) { firstCorner.Add(edge, corner); return; }
            if (first >= 0)
            {
                firstCorner[edge] = ~first;
                secondCorner[first] = corner;
                return;
            }
            List<int> fan;
            if (!multiple.TryGetValue(edge, out fan))
            {
                first = ~first;
                fan = new List<int> { first, secondCorner[first] };
                multiple.Add(edge, fan);
            }
            fan.Add(corner);
        }

        bool HasCoplanarPair(long edge, List<int> fan)
        {
            V3 a = microns[(int)(edge >> 32)];
            V3 side = V3.Minus(microns[(int)edge], a);
            for (int i = 0; i < fan.Count; i++)
            {
                V3 first = V3.Minus(microns[welded[mesh.Indices[fan[i]]]], a);
                V3 normal = V3.Cross(first, side);
                for (int j = i + 1; j < fan.Count; j++)
                {
                    V3 second = V3.Minus(microns[welded[mesh.Indices[fan[j]]]], a);
                    // Coordinates are integer micrometres, so exact coplanarity
                    // is meaningful here. Opposite sides give a zero turn in
                    // the slicer's angular ordering of the nonmanifold fan.
                    if (V3.Dot(normal, second) == 0 && V3.Dot(normal, V3.Cross(side, second)) >= 0)
                        return true;
                }
            }
            return false;
        }

        void Mark(int corner)
        {
            int start = corner - corner % 3;
            for (int i = start; i < start + 3; i++) risk.Add(mesh.Indices[i]);
        }
    }
}
