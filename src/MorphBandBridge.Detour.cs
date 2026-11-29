using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        sealed partial class Builder
        {
            // A direct connection can cross a cavity in the host. Search instead
            // through its free volume near the branch. The lattice proposes a
            // centreline; the final swept triangular solid has its own mesh checks.
            bool TryDetour(int group)
            {
                if (groups[group].Count == 0)
                    return false;
                V3 lo = sockets[groups[group][0]].P, hi = lo;
                foreach (int socket in groups[group])
                {
                    V3 p = sockets[socket].P;
                    lo = new V3(Math.Min(lo.X, p.X), Math.Min(lo.Y, p.Y), Math.Min(lo.Z, p.Z));
                    hi = new V3(Math.Max(hi.X, p.X), Math.Max(hi.Y, p.Y), Math.Max(hi.Z, p.Z));
                }
                double pad = Math.Max(5 * pitch, spec.Period * .55);
                V3 a = new V3(Math.Max(spec.XMin, lo.X - pad), Math.Max(spec.YMin, lo.Y - pad), Math.Max(spec.ZMin, lo.Z - pad));
                V3 b = new V3(Math.Min(spec.XMax, hi.X + pad), Math.Min(spec.YMax, hi.Y + pad), Math.Min(spec.ZMax, hi.Z + pad));
                if (axis == GradingAxis.X)
                {
                    a.X = Math.Max(a.X, left);
                    b.X = Math.Min(b.X, right);
                }
                if (axis == GradingAxis.Y)
                {
                    a.Y = Math.Max(a.Y, left);
                    b.Y = Math.Min(b.Y, right);
                }
                if (axis == GradingAxis.Z)
                {
                    a.Z = Math.Max(a.Z, left);
                    b.Z = Math.Min(b.Z, right);
                }
                double h = Math.Max(spec.Period / spec.Samples * .45, Math.Pow((b.X - a.X) * (b.Y - a.Y) * (b.Z - a.Z) / 350000.0, 1.0 / 3));
                var grid = new FreeGrid(this, a, b, h);
                return grid.FindPath(group);
            }

            sealed class FreeGrid
            {
                readonly Builder b;
                readonly V3 start, step;
                readonly double pitch;
                readonly int nx, ny, nz, layer;
                readonly byte[] status;
                readonly int[] from, source;
                readonly Queue<int> queue = new Queue<int>();
                internal FreeGrid(Builder builder, V3 lo, V3 hi, double h)
                {
                    b = builder;
                    start = lo;
                    V3 span = V3.Minus(hi, lo);
                    h = Math.Max(h, Math.Max(span.X, Math.Max(span.Y, span.Z)) / 65536);
                    while (Math.Ceiling(span.X / h) * Math.Ceiling(span.Y / h) * Math.Ceiling(span.Z / h) > 500000)
                        h *= 1.1;
                    pitch = h;
                    nx = Math.Max(1, (int)Math.Ceiling((hi.X - lo.X) / h));
                    ny = Math.Max(1, (int)Math.Ceiling((hi.Y - lo.Y) / h));
                    nz = Math.Max(1, (int)Math.Ceiling((hi.Z - lo.Z) / h));
                    step = new V3((hi.X - lo.X) / nx, (hi.Y - lo.Y) / ny, (hi.Z - lo.Z) / nz);
                    layer = nx * ny;
                    int count = layer * nz;
                    status = new byte[count];
                    from = new int[count];
                    source = new int[count];
                }

                V3 Point(int id)
                {
                    return new V3(start.X + (id % nx + .5) * step.X, start.Y + (id / nx % ny + .5) * step.Y, start.Z + (id / layer + .5) * step.Z);
                }

                bool Open(int id)
                {
                    if (status[id] == 0)
                    {
                        V3 p = Point(id);
                        bool valid = b.Free(p) && b.material.UnsignedDistance(p) > .055 * pitch &&
                            (b.host == null || b.host.UnsignedDistance(p) > .055 * pitch);
                        status[id] = (byte)(valid ? 1 : 2);
                    }
                    return status[id] == 1;
                }

                internal bool FindPath(int group)
                {
                    var sockets = b.groups[group];
                    for (int i = 0; i < sockets.Count; i++)
                    {
                        if ((i & 127) == 0) b.token.ThrowIfCancellationRequested();
                        Socket s = b.sockets[sockets[i]];
                        if (b.used.Contains(s.Face))
                            continue;
                        int x = (int)((s.P.X - start.X) / step.X), y = (int)((s.P.Y - start.Y) / step.Y), z = (int)((s.P.Z - start.Z) / step.Z);
                        for (int k = Math.Max(0, z - 2); k <= Math.Min(nz - 1, z + 2); k++)
                            for (int j = Math.Max(0, y - 2); j <= Math.Min(ny - 1, y + 2); j++)
                                for (int u = Math.Max(0, x - 2); u <= Math.Min(nx - 1, x + 2); u++)
                                {
                                    int id = k * layer + j * nx + u;
                                    if (source[id] != 0 || !Open(id))
                                        continue;
                                    V3 v = V3.Minus(Point(id), s.P);
                                    if (V3.Dot(v, s.Normal) < .08 * Length(v) || !b.ClearSegment(s.P, Point(id), pitch / 5))
                                        continue;
                                    source[id] = i + 1;
                                    from[id] = -1;
                                    queue.Enqueue(id);
                                }
                    }
                    int visited = 0;
                    while (queue.Count != 0)
                    {
                        int id = queue.Dequeue();
                        if ((visited++ & 63) == 0)
                            b.token.ThrowIfCancellationRequested();
                        V3 p = Point(id);
                        Bin bin = b.Cell(p);
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dy = -1; dy <= 1; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    List<int> candidates;
                                    if (!b.bins.TryGetValue(new Bin(bin.X + dx, bin.Y + dy, bin.Z + dz), out candidates))
                                        continue;
                                    foreach (int socketId in candidates)
                                    {
                                        Socket target = b.sockets[socketId];
                                        if (Find(b.parent, target.Group) == Find(b.parent, group) || b.used.Contains(target.Face))
                                            continue;
                                        V3 diff = V3.Minus(p, target.P);
                                        if (Squared(diff) > 4 * pitch * pitch || V3.Dot(diff, target.Normal) < .08 * Length(diff) ||
                                           !b.ClearSegment(p, target.P, pitch / 5))
                                            continue;
                                        Socket s = b.sockets[sockets[source[id] - 1]];
                                        var path = new List<V3> { target.P };
                                        for (int q = id; q >= 0; q = from[q])
                                            path.Add(Point(q));
                                        path.Add(s.P);
                                        path.Reverse();
                                        var shortPath = Smooth(path);
                                        double radius = Math.Min(pitch * .18, Math.Min(s.Size, target.Size) * 1.5);
                                        if (b.MakeTube(s, target, shortPath, radius) || b.MakeTube(s, target, shortPath, radius * .2))
                                            return true;
                                    }
                                }
                        int ix = id % nx, iy = id / nx % ny, iz = id / layer;
                        for (int dz = -1; dz <= 1; dz++)
                            for (int dy = -1; dy <= 1; dy++)
                                for (int dx = -1; dx <= 1; dx++)
                                {
                                    if ((uint)(ix + dx) >= nx || (uint)(iy + dy) >= ny || (uint)(iz + dz) >= nz)
                                        continue;
                                    int next = id + dx + nx * dy + layer * dz;
                                    if (source[next] != 0 || !Open(next) || !b.Free(Mix(p, Point(next), .5)))
                                        continue;
                                    source[next] = source[id];
                                    from[next] = id;
                                    queue.Enqueue(next);
                                }
                    }
                    return false;
                }

                V3[] Smooth(List<V3> path)
                {
                    var retained = new List<V3> { path[0] };
                    int i = 0;
                    while (i + 1 < path.Count)
                    {
                        int j = path.Count - 1;
                        while (j > i + 1 && !b.ClearSegment(path[i], path[j], pitch / 8))
                            j--;
                        retained.Add(path[j]);
                        i = j;
                    }
                    return retained.ToArray();
                }
            }

            bool ClearSegment(V3 a, V3 b, double step)
            {
                int count = Math.Max(3, (int)Math.Ceiling(Length(V3.Minus(b, a)) / step));
                for (int i = 1; i < count; i++)
                    if (!Free(Mix(a, b, (double)i / count)))
                        return false;
                return true;
            }
        }
    }
}
