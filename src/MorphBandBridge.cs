using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        internal static MeshData Connect(MeshData mesh, Spec spec, Plate plate, GradingAxis axis,
                                         double left, double right, CancellationToken token,
                                         out int bridges, out int bandBodiesBefore)
        {
            int[] labels = BandFaces(mesh, axis, left, right, token, out bandBodiesBefore);
            bridges = 0;
            if (bandBodiesBefore == 1)
                return mesh;
            if (bandBodiesBefore == 0)
                throw new ArgumentException("В переходной полосе нет материала.");
            MeshData prepared = PrepareSockets(mesh, labels, bandBodiesBefore, axis, left, right, token);
            if (prepared != mesh)
            {
                int preparedCount;
                labels = BandFaces(prepared, axis, left, right, token, out preparedCount);
                if (preparedCount != bandBodiesBefore)
                    throw new InvalidOperationException("Изменилось число ветвей при подготовке точек присоединения.");
            }
            var builder = new Builder(prepared, spec, plate, axis, left, right, token, labels, bandBodiesBefore);
            MeshData result = builder.Build();
            result.Refinement = mesh.Refinement;
            int remaining;
            BandFaces(result, axis, left, right, token, out remaining);
            if (remaining != 1)
                throw new ArgumentException("Перемычки не объединили весь материал внутри полосы.");
            bridges = builder.Count;
            return result;
        }

        struct Socket
        {
            internal int Face, Group;
            internal V3 P, Normal;
            internal double Size;
        }

        struct Bin : IEquatable<Bin>
        {
            internal int X, Y, Z;
            internal Bin(int x, int y, int z)
            {
                X = x;
                Y = y;
                Z = z;
            }
            public bool Equals(Bin b)
            {
                return X == b.X && Y == b.Y && Z == b.Z;
            }
            public override bool Equals(object b)
            {
                return b is Bin && Equals((Bin)b);
            }
            public override int GetHashCode()
            {
                unchecked
                {
                    return (X * 397 ^ Y) * 397 ^ Z;
                }
            }
        }

        sealed partial class Builder
        {
            readonly MeshData mesh;
            readonly Spec spec;
            readonly GradingAxis axis;
            readonly double left, right, pitch;
            readonly CancellationToken token;
            readonly SolidDomain material, host;
            readonly MorphBandBridgeCheck check;
            readonly List<int>[] groups;
            readonly Socket[] sockets;
            readonly int[] parent;
            readonly Dictionary<Bin, List<int>> bins = new Dictionary<Bin, List<int>>();
            readonly HashSet<int> used = new HashSet<int>();
            readonly List<V3> extraVertices = new List<V3>();
            readonly List<int> sides = new List<int>();
            internal int Count;

            internal Builder(MeshData mesh, Spec spec, Plate plate, GradingAxis axis, double left,
                             double right, CancellationToken token, int[] labels, int count)
            {
                this.mesh = mesh;
                this.spec = spec;
                this.axis = axis;
                this.left = left;
                this.right = right;
                this.token = token;
                pitch = Math.Min(spec.Period / 12, (right - left) / 3);
                check = new MorphBandBridgeCheck(mesh, spec, plate, axis, left, right, token);
                material = check.Material;
                host = check.Container;
                groups = new List<int>[count];
                parent = new int[count];
                for (int i = 0; i < count; i++)
                {
                    groups[i] = new List<int>();
                    parent[i] = i;
                }
                // A socket belongs to both a branch and a spatial bin. Keep its
                // geometry once; the sorted branches and trial lists store IDs.
                int capacity = 0;
                for (int f = 0; f < labels.Length; f++)
                {
                    if ((f & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (labels[f] >= 0 && InSlab(Corner(f, 0)) && InSlab(Corner(f, 1)) && InSlab(Corner(f, 2)))
                        capacity++;
                }
                sockets = new Socket[capacity];
                int next = 0;
                for (int f = 0; f < labels.Length; f++)
                {
                    if ((f & 4095) == 0)
                        token.ThrowIfCancellationRequested();
                    if (labels[f] < 0)
                        continue;
                    V3 a = Corner(f, 0), b = Corner(f, 1), c = Corner(f, 2);
                    if (!InSlab(a) || !InSlab(b) || !InSlab(c))
                        continue;
                    V3 ab = V3.Minus(b, a), ac = V3.Minus(c, a), normal = V3.Cross(ab, ac);
                    double twiceArea = Length(normal);
                    if (twiceArea == 0)
                        continue;
                    var s = new Socket
                    {
                        Face = f,
                        Group = labels[f],
                        P = Scale(Sum(Sum(a, b), c), 1.0 / 3),
                        Normal = Scale(normal, 1 / twiceArea),
                        Size = twiceArea / (Length(ab) + Length(ac) + Length(V3.Minus(b, c)))
                    };
                    int id = next++;
                    sockets[id] = s;
                    groups[s.Group].Add(id);
                    Bin key = Cell(s.P);
                    List<int> list;
                    if (!bins.TryGetValue(key, out list))
                        bins.Add(key, list = new List<int>());
                    list.Add(id);
                }
            }

            internal MeshData Build()
            {
                int[] order = new int[groups.Length];
                for (int i = 0; i < order.Length; i++)
                    order[i] = i;
                Array.Sort(order, (a, b) => groups[a].Count.CompareTo(groups[b].Count));
                // Prefer well-conditioned triangular openings. Smaller patches are
                // retained as alternate attachments for short terminal branches.
                foreach (var group in groups)
                    group.Sort((a, b) => sockets[b].Size.CompareTo(sockets[a].Size));
                for (int sweep = 0; sweep < 2 && Count + 1 < groups.Length; sweep++)
                    foreach (int group in order)
                    {
                        token.ThrowIfCancellationRequested();
                        if (Count + 1 == groups.Length)
                            break;
                        if (Find(parent, group) == Find(parent, order[order.Length - 1]))
                            continue;
                        TryGroup(group, sweep);
                    }
                foreach (int group in order)
                    if (Find(parent, group) != Find(parent, order[order.Length - 1]))
                        TryDetour(group);
                if (Count + 1 != groups.Length)
                    throw new ArgumentException(String.Format("Удалось соединить {0} из {1} отдельных ветвей внутри полосы. Измените ширину, центр перехода или детализацию.", Count, groups.Length - 1));
                var faces = new int[mesh.Indices.Length - 3 * used.Count + sides.Count];
                int dest = 0;
                for (int f = 0; f < mesh.Indices.Length / 3; f++)
                {
                    if ((f & 4095) == 0) token.ThrowIfCancellationRequested();
                    if (!used.Contains(f))
                        for (int j = 0; j < 3; j++) faces[dest++] = mesh.Indices[3 * f + j];
                }
                sides.CopyTo(faces, dest);
                var vertices = new V3[mesh.Vertices.Length + extraVertices.Count];
                Array.Copy(mesh.Vertices, vertices, mesh.Vertices.Length);
                extraVertices.CopyTo(vertices, mesh.Vertices.Length);
                return new MeshData { Vertices = vertices, Indices = faces };
            }

            bool TryGroup(int group, int sweep)
            {
                var list = groups[group];
                int stride = sweep == 0 ? Math.Max(1, list.Count / 64) : Math.Max(1, list.Count / 768);
                var candidates = new List<int>();
                for (int ix = 0; ix < list.Count; ix += stride)
                {
                    token.ThrowIfCancellationRequested();
                    Socket a = sockets[list[ix]];
                    if (used.Contains(a.Face))
                        continue;
                    candidates.Clear();
                    Bin bin = Cell(a.P);
                    int range = sweep == 0 ? 3 : 5;
                    for (int dz = -range; dz <= range; dz++)
                        for (int dy = -range; dy <= range; dy++)
                            for (int dx = -range; dx <= range; dx++)
                            {
                                List<int> bucket;
                                if (!bins.TryGetValue(new Bin(bin.X + dx, bin.Y + dy, bin.Z + dz), out bucket))
                                    continue;
                                foreach (int id in bucket)
                                {
                                    Socket b = sockets[id];
                                    if (Find(parent, b.Group) == Find(parent, group) || used.Contains(b.Face))
                                        continue;
                                    V3 travel = V3.Minus(b.P, a.P);
                                    if (V3.Dot(travel, a.Normal) <= .002 * Length(travel) || V3.Dot(travel, b.Normal) >= -.002 * Length(travel))
                                        continue;
                                    candidates.Add(id);
                                }
                            }
                    candidates.Sort((b, c) => Squared(V3.Minus(a.P, sockets[b].P)).CompareTo(Squared(V3.Minus(a.P, sockets[c].P))));
                    int each = sweep == 0 ? 300 : 1600;
                    for (int j = 0; j < Math.Min(each, candidates.Count); j++)
                    {
                        if ((j & 127) == 0)
                            token.ThrowIfCancellationRequested();
                        int ci = j < each / 2 || candidates.Count <= each ? j :
                            each / 2 + (int)((long)(j - each / 2) * (candidates.Count - each / 2) / (each - each / 2));
                        Socket b = sockets[candidates[ci]];
                        if (TryStraight(a, b))
                            return true;
                    }
                }
                return false;
            }

            bool TryStraight(Socket a, Socket b)
            {
                V3 mid = Mix(a.P, b.P, .5);
                if (!Free(mid) || !Free(Mix(a.P, b.P, .25)) || !Free(Mix(a.P, b.P, .75)))
                    return false;
                for (int i = 1; i < 16; i += 2)
                    if (!Free(Mix(a.P, b.P, i / 16.0)))
                        return false;
                double length = Length(V3.Minus(a.P, b.P));
                double radius = Math.Min(Math.Min(spec.Period * .014, length * .12), 2 * Math.Min(a.Size, b.Size));
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (MakeTube(a, b, new[] { a.P, b.P }, radius))
                        return true;
                    radius *= .25;
                }
                return false;
            }

            V3 Corner(int f, int j)
            {
                return mesh.Vertices[mesh.Indices[3 * f + j]];
            }
            bool InSlab(V3 p)
            {
                double u = GradedProfile.Coordinate(p, axis);
                return u >= left && u <= right;
            }
            bool Free(V3 p)
            {
                return InSlab(p) && (host == null || host.Contains(p)) && !material.Contains(p);
            }
            Bin Cell(V3 p)
            {
                return new Bin((int)Math.Floor(p.X / pitch), (int)Math.Floor(p.Y / pitch), (int)Math.Floor(p.Z / pitch));
            }
        }

        static double Squared(V3 p)
        {
            return V3.Dot(p, p);
        }
        static double Length(V3 p)
        {
            return Math.Sqrt(Squared(p));
        }
        static V3 Scale(V3 p, double t)
        {
            return new V3(p.X * t, p.Y * t, p.Z * t);
        }
        static V3 Sum(V3 a, V3 b)
        {
            return new V3(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        }
        static V3 Mix(V3 a, V3 b, double t)
        {
            return Sum(a, Scale(V3.Minus(b, a), t));
        }
        static V3 Stl(V3 p)
        {
            return new V3((float)p.X, (float)p.Y, (float)p.Z);
        }
    }
}
