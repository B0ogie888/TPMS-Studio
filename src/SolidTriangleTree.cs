using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    // A spatial index for triangle distances, shared by closed solids and open surface patches.
    internal class TriangleTree
    {
        protected const int MaxLeafFaces = 8;
        protected readonly MeshData mesh;
        protected readonly int[] order;
        protected V3[] centers;
        protected sealed class Node
        {
            internal V3 Min, Max;
            internal int Start, End;
            internal Node Left, Right;
        }
        protected readonly Node root;

        internal TriangleTree(MeshData source, CancellationToken token)
        {
            mesh = source;
            int count = mesh.Indices.Length / 3;
            order = Enumerable.Range(0, count).ToArray();
            centers = new V3[count];
            for (int i = 0; i < count; i++)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                V3 a = Point(i, 0), b = Point(i, 1), c = Point(i, 2);
                centers[i] = new V3((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3, (a.Z + b.Z + c.Z) / 3);
            }
            root = Build(0, count, token);
        }

        protected V3 Point(int face, int i)
        {
            return mesh.Vertices[mesh.Indices[face * 3 + i]];
        }
        protected static V3 Min(V3 a, V3 b)
        {
            return new V3(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z));
        }
        protected static V3 Max(V3 a, V3 b)
        {
            return new V3(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z));
        }
        static double Coordinate(V3 p, int axis)
        {
            return axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;
        }
        Node Build(int begin, int end, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var n = new Node { Start = begin, End = end };
            if (end - begin <= MaxLeafFaces)
            {
                n.Min = n.Max = Point(order[begin], 0);
                for (int i = begin; i < end; i++)
                    for (int j = 0; j < 3; j++)
                    {
                        V3 point = Point(order[i], j);
                        n.Min = Min(n.Min, point);
                        n.Max = Max(n.Max, point);
                    }
                return n;
            }

            V3 centerMin = centers[order[begin]], centerMax = centerMin;
            for (int i = begin + 1; i < end; i++)
            {
                V3 center = centers[order[i]];
                centerMin = Min(centerMin, center);
                centerMax = Max(centerMax, center);
            }
            V3 size = V3.Minus(centerMax, centerMin);
            int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
            double split = (Coordinate(centerMin, axis) + Coordinate(centerMax, axis)) / 2;
            int middle = begin;
            for (int i = begin; i < end; i++)
                if (Coordinate(centers[order[i]], axis) < split)
                {
                    int swap = order[middle];
                    order[middle++] = order[i];
                    order[i] = swap;
                }
            // Midpoint partition is linear. A median split avoids deep trees for clustered input.
            if (Math.Min(middle - begin, end - middle) < (end - begin) / 4)
            {
                Array.Sort(order, begin, end - begin,
                           Comparer<int>.Create((a, b) => Coordinate(centers[a], axis).CompareTo(Coordinate(centers[b], axis))));
                middle = begin + (end - begin) / 2;
            }
            n.Left = Build(begin, middle, token);
            n.Right = Build(middle, end, token);
            n.Min = Min(n.Left.Min, n.Right.Min);
            n.Max = Max(n.Left.Max, n.Right.Max);
            return n;
        }

        protected static double BoxDistance(Node n, V3 p)
        {
            double x = Math.Max(0, Math.Max(n.Min.X - p.X, p.X - n.Max.X));
            double y = Math.Max(0, Math.Max(n.Min.Y - p.Y, p.Y - n.Max.Y));
            double z = Math.Max(0, Math.Max(n.Min.Z - p.Z, p.Z - n.Max.Z));
            return x * x + y * y + z * z;
        }
        static double SegmentDistance(V3 a, V3 b, V3 p)
        {
            V3 ab = V3.Minus(b, a), ap = V3.Minus(p, a);
            double t = Math.Max(0, Math.Min(1, V3.Dot(ab, ap) / V3.Dot(ab, ab)));
            var d = new V3(ap.X - t * ab.X, ap.Y - t * ab.Y, ap.Z - t * ab.Z);
            return V3.Dot(d, d);
        }
        protected static double TriangleDistance(V3 a, V3 b, V3 c, V3 p)
        {
            V3 ab = V3.Minus(b, a), bc = V3.Minus(c, b), ca = V3.Minus(a, c);
            V3 n = V3.Cross(ab, V3.Minus(c, a)), ap = V3.Minus(p, a);
            if (V3.Dot(V3.Cross(ab, ap), n) >= 0 && V3.Dot(V3.Cross(bc, V3.Minus(p, b)), n) >= 0 &&
                V3.Dot(V3.Cross(ca, V3.Minus(p, c)), n) >= 0)
            {
                double d = V3.Dot(ap, n);
                return d * d / V3.Dot(n, n);
            }
            return Math.Min(SegmentDistance(a, b, p), Math.Min(SegmentDistance(b, c, p), SegmentDistance(c, a, p)));
        }
        protected void Closest(Node n, V3 p, ref double best)
        {
            if (n.Left == null)
            {
                for (int i = n.Start; i < n.End; i++)
                {
                    int f = order[i];
                    best = Math.Min(best, TriangleDistance(Point(f, 0), Point(f, 1), Point(f, 2), p));
                }
                return;
            }
            Node first = n.Left, second = n.Right;
            double left = BoxDistance(first, p), right = BoxDistance(second, p);
            if (right < left)
            {
                first = n.Right;
                second = n.Left;
                double tmp = left;
                left = right;
                right = tmp;
            }
            if (left < best)
                Closest(first, p, ref best);
            if (right < best)
                Closest(second, p, ref best);
        }
        internal double UnsignedDistance(V3 point)
        {
            double squared = double.PositiveInfinity;
            Closest(root, point, ref squared);
            return Math.Sqrt(squared);
        }
    }
}
