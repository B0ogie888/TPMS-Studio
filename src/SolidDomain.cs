using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    // Triangle BVH for closest-point and even/odd point-in-solid queries.
    internal sealed partial class SolidDomain : TriangleTree
    {
        readonly int[] component;
        internal int FaceCount { get { return order.Length; } }
        readonly double boundaryEpsilon;
        readonly object sampleLock = new object();
        double[] samples;
        double[] cachedX, cachedY, cachedZ;
        bool cachedLocal;
        internal double Volume { get; private set; }
        internal V3 Minimum
        {
            get {
                return root.Min;
            }
        }
        internal V3 Maximum
        {
            get {
                return root.Max;
            }
        }
        internal MeshData CopyMesh()
        {
            return new MeshData { Vertices = (V3[])mesh.Vertices.Clone(), Indices = (int[])mesh.Indices.Clone() };
        }

        internal SolidDomain(MeshData source, CancellationToken token, HashSet<int> contacts = null) : base(source, token)
        {
            component = new int[order.Length];
            double span =
                Math.Max(root.Max.X - root.Min.X, Math.Max(root.Max.Y - root.Min.Y, root.Max.Z - root.Min.Z));
            boundaryEpsilon = Math.Max(span * 1e-12, 2e-13);
            OrientAndMeasure(token);
            centers = null; // The BVH and shell labels suffice for subsequent solid queries.
            ValidateIntersections(token, contacts);
        }


        static int Root(int[] parents, int a)
        {
            while (parents[a] != a)
            {
                parents[a] = parents[parents[a]];
                a = parents[a];
            }
            return a;
        }
        void OrientAndMeasure(CancellationToken token)
        {
            int n = order.Length;
            // Path compression turns this same array into the permanent per-face shell labels.
            int[] parents = component;
            for (int f = 0; f < n; f++) parents[f] = f;
            var adjacent = new Dictionary<long, int>(EdgeKeyComparer.Instance);
            for (int f = 0; f < n; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                for (int j = 0; j < 3; j++)
                {
                    int a = mesh.Indices[3 * f + j], b = mesh.Indices[3 * f + (j + 1) % 3];
                    long edge = ((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b);
                    int other;
                    if (adjacent.TryGetValue(edge, out other))
                    {
                        parents[Root(parents, f)] = Root(parents, other);
                        adjacent.Remove(edge);
                    }
                    else
                        adjacent.Add(edge, f);
                }
            }
            var volume6 = new double[n];
            var shellAtVertex = new int[mesh.Vertices.Length];
            for (int i = 0; i < shellAtVertex.Length; i++)
                shellAtVertex[i] = -1;
            for (int f = 0; f < n; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                int shell = component[f] = Root(parents, f);
                for (int j = 0; j < 3; j++)
                {
                    int v = mesh.Indices[3 * f + j];
                    if (shellAtVertex[v] >= 0 && shellAtVertex[v] != shell)
                        throw new InvalidDataException("Оболочки STL касаются в неманифолдной вершине.");
                    shellAtVertex[v] = shell;
                }
                V3 o = Point(shell, 0);
                volume6[shell] +=
                    V3.Dot(V3.Minus(Point(f, 0), o), V3.Cross(V3.Minus(Point(f, 1), o), V3.Minus(Point(f, 2), o)));
            }
            var reverse = new bool[n];
            for (int f = 0; f < n; f++)
                if (component[f] == f)
                {
                    token.ThrowIfCancellationRequested();
                    if (volume6[f] == 0)
                        throw new InvalidDataException("Замкнутая оболочка STL имеет нулевой объём.");
                    // A point on this shell can be tested against all OTHER shells without a ray offset.
                    bool cavity = (Crossings(root, centers[f], f) & 1) != 0;
                    reverse[f] = (volume6[f] < 0) != cavity;
                    Volume += (cavity ? -1 : 1) * Math.Abs(volume6[f]) / 6;
                }
            if (!(Volume > 0))
                throw new InvalidDataException("STL не задаёт положительного объёма материала.");
            for (int f = 0; f < n; f++)
                if (reverse[component[f]])
                {
                    int i = 3 * f, swap = mesh.Indices[i + 1];
                    mesh.Indices[i + 1] = mesh.Indices[i + 2];
                    mesh.Indices[i + 2] = swap;
                }
        }
        static double CrossYZ(V3 a, V3 b, V3 p)
        {
            // The query is the common origin on both neighbouring triangles. Exchanging
            // edge endpoints now produces exactly the opposite floating-point result.
            return (a.Y - p.Y) * (b.Z - p.Z) - (a.Z - p.Z) * (b.Y - p.Y);
        }
        // Lexicographic half-open rule counts shared projected edges exactly once.
        static bool PositiveEdge(double e, V3 a, V3 b)
        {
            return e > 0 || (e == 0 && (b.Z > a.Z || (b.Z == a.Z && b.Y < a.Y)));
        }
        internal static bool CrossesPositiveX(V3 a, V3 b, V3 c, V3 p)
        {
            double den = CrossYZ(a, b, c);
            if (den == 0) return false;
            if (den < 0)
            {
                V3 tmp = b; b = c; c = tmp;
            }
            double u = CrossYZ(b,c,p), v = CrossYZ(c,a,p), w = CrossYZ(a,b,p);
            return PositiveEdge(u,b,c) && PositiveEdge(v,c,a) && PositiveEdge(w,a,b) &&
                   (a.X-p.X)*u + (b.X-p.X)*v + (c.X-p.X)*w > 0;
        }
        int Crossings(Node n, V3 p, int exclude)
        {
            if (n.Max.X <= p.X || p.Y < n.Min.Y || p.Y > n.Max.Y || p.Z < n.Min.Z || p.Z > n.Max.Z)
                return 0;
            if (n.Left != null)
                return Crossings(n.Left, p, exclude) + Crossings(n.Right, p, exclude);
            int hits = 0;
            for (int i = n.Start; i < n.End; i++)
            {
                int f = order[i];
                if (component[f] == exclude)
                    continue;
                if (CrossesPositiveX(Point(f,0),Point(f,1),Point(f,2),p))
                    hits++;
            }
            return hits;
        }
        internal bool Contains(V3 p)
        {
            return (Crossings(root, p, -1) & 1) != 0;
        }
        double SignedDistance(V3 p)
        {
            double best = double.MaxValue;
            Closest(root, p, ref best);
            if (best <= boundaryEpsilon * boundaryEpsilon)
                return 0;
            return (Contains(p) ? -1 : 1) * Math.Sqrt(best);
        }
        internal double[] Sample(double[] xs, double[] ys, double[] zs, CancellationToken token, bool local = false)
        {
            lock (sampleLock) if (samples != null && cachedLocal == local && cachedX.SequenceEqual(xs) && cachedY.SequenceEqual(ys) &&
                                  cachedZ.SequenceEqual(zs)) return samples;
            var values = new double[xs.Length * ys.Length * zs.Length];
            if (local) SampleLocalBoundary(xs,ys,zs,values,token);
            else
            {
            int index = 0;
            for (int z = 0; z < zs.Length; z++)
                for (int y = 0; y < ys.Length; y++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int x = 0; x < xs.Length; x++)
                        values[index++] = SignedDistance(new V3(xs[x], ys[y], zs[z]));
                }
            }
            // Calibrations for different wall thicknesses share the same inner approximation.
            new InteriorGrid(this, xs, ys, zs, values, token).Constrain();
            lock (sampleLock)
            {
                cachedX = xs;
                cachedLocal = local;
                cachedY = ys;
                cachedZ = zs;
                samples = values;
            }
            return values;
        }
    }
}
