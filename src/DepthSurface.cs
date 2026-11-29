using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // Distances use the closed triangles in the selected patch, including their
    // edges and vertices. An unselected face, even one bounding a hole, is ignored.
    public sealed class DepthSurface
    {
        readonly TriangleTree tree;

        DepthSurface(MeshData patch, CancellationToken token)
        {
            tree = new TriangleTree(patch, token);
        }

        public static DepthSurface Create(Plate plate, int[] faceIndices, CancellationToken token)
        {
            if (plate == null) throw new ArgumentNullException("plate");
            if (faceIndices == null || faceIndices.Length == 0 || faceIndices.Length > plate.FaceCount)
                throw new ArgumentException("Выберите участок поверхности исходного STL.");
            token.ThrowIfCancellationRequested();
            MeshData boundary = plate.BoundaryMesh;
            var selected = new bool[plate.FaceCount];
            var indices = new int[3*faceIndices.Length];
            for (int i = 0; i < faceIndices.Length; i++)
            {
                if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                int face = faceIndices[i];
                if ((uint)face >= selected.Length || selected[face])
                    throw new ArgumentException("Список выбранных граней содержит повтор или индекс вне исходной оболочки.");
                selected[face] = true;
                Array.Copy(boundary.Indices,3*face,indices,3*i,3);
            }
            return new DepthSurface(new MeshData { Vertices=boundary.Vertices, Indices=indices }, token);
        }

        public double Distance(V3 point) { return tree.UnsignedDistance(point); }

        // Grow over shared edges using the local angle of the adjacent face
        // normals. This follows a curved flank all the way round a cylinder,
        // but stops when it meets a sharp rim, the end cap or a separate shell.
        public static int[] GrowPatch(MeshData boundary, int seedFace, double maxAngleDegrees, CancellationToken token)
        {
            if (boundary == null || boundary.Indices == null || boundary.Vertices == null ||
                boundary.Indices.Length % 3 != 0) throw new ArgumentException("Нет исходной треугольной оболочки.");
            int count = boundary.Indices.Length / 3;
            if ((uint)seedFace >= count || !(maxAngleDegrees >= 0 && maxAngleDegrees <= 180))
                throw new ArgumentException("Проверьте выбранную грань и угол между соседними гранями.");
            var normals = new V3[count];
            var neighbors = new int[3*count];
            var edges = new Dictionary<long,int>(EdgeKeyComparer.Instance);
            for (int f = 0; f < count; f++)
            {
                if ((f & 1023) == 0) token.ThrowIfCancellationRequested();
                int first = 3*f;
                for (int k = 0; k < 3; k++)
                {
                    int a = boundary.Indices[first+k], b = boundary.Indices[first+(k+1)%3];
                    if ((uint)a >= boundary.Vertices.Length || (uint)b >= boundary.Vertices.Length)
                        throw new ArgumentException("Неверный индекс вершины исходной поверхности.");
                    long key = ((long)Math.Min(a,b)<<32) | (uint)Math.Max(a,b);
                    int previous;
                    if (edges.TryGetValue(key,out previous))
                    {
                        neighbors[first+k] = previous/3+1;
                        neighbors[previous] = f+1;
                        edges.Remove(key);
                    }
                    else edges.Add(key,first+k);
                }
                V3 a0=boundary.Vertices[boundary.Indices[first]], a1=boundary.Vertices[boundary.Indices[first+1]],
                    a2=boundary.Vertices[boundary.Indices[first+2]];
                V3 n = V3.Cross(V3.Minus(a1,a0),V3.Minus(a2,a0));
                double size = Math.Sqrt(V3.Dot(n,n));
                if (!(size > 0)) throw new ArgumentException("В исходной поверхности есть вырожденная грань.");
                normals[f] = new V3(n.X/size,n.Y/size,n.Z/size);
            }
            double cosine = Math.Cos(maxAngleDegrees*Math.PI/180) - 1e-12;
            var queue = new List<int> { seedFace };
            var found = new bool[count];
            found[seedFace] = true;
            for (int head = 0; head < queue.Count; head++)
            {
                if ((head & 1023) == 0) token.ThrowIfCancellationRequested();
                int face = queue[head];
                for (int k = 0; k < 3; k++)
                {
                    int other = neighbors[3*face+k]-1;
                    if (other < 0 || found[other] || V3.Dot(normals[face],normals[other]) < cosine) continue;
                    found[other] = true;
                    queue.Add(other);
                }
            }
            queue.Sort();
            return queue.ToArray();
        }
    }
}
