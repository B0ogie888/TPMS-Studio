using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        sealed partial class Builder
        {
            bool MakeTube(Socket a, Socket b, V3[] path, double radius)
            {
                var rings = new List<V3[]>();
                var capA = new[] { Corner(a.Face, 0), Corner(a.Face, 1), Corner(a.Face, 2) };
                rings.Add(capA);
                V3 up = V3.Minus(capA[0], a.P);
                for (int i = 0; i < path.Length - 1; i++)
                {
                    V3 direction = V3.Minus(path[i + 1], path[i]);
                    double length = Length(direction);
                    if (length <= 0)
                        return false;
                    direction = Scale(direction, 1 / length);
                    if (i == 0 && !Ring(rings, Mix(path[i], path[i + 1], .045), direction, radius, ref up))
                        return false;
                    if (i + 1 < path.Length - 1)
                    {
                        V3 next = V3.Minus(path[i + 2], path[i + 1]);
                        V3 tangent = Sum(direction, Scale(next, 1 / Length(next)));
                        if (Length(tangent) < 1e-9)
                            return false;
                        if (!Ring(rings, path[i + 1], Scale(tangent, 1 / Length(tangent)), radius, ref up))
                            return false;
                    }
                    else if (!Ring(rings, Mix(path[i], path[i + 1], .955), direction, radius, ref up))
                        return false;
                }
                var capB = new[] { Corner(b.Face, 0), Corner(b.Face, 2), Corner(b.Face, 1) };
                int shift = Align(rings[rings.Count - 1], capB);
                rings.Add(new[] { capB[shift], capB[(shift + 1) % 3], capB[(shift + 2) % 3] });
                var points = new V3[rings.Count * 3];
                var local = new List<int>();
                for (int i = 0; i < rings.Count; i++)
                {
                    Array.Copy(rings[i], 0, points, 3 * i, 3);
                    if (i == 0)
                        continue;
                    for (int j = 0; j < 3; j++)
                    {
                        int u = 3 * (i - 1) + j, v = 3 * (i - 1) + (j + 1) % 3;
                        local.Add(u);
                        local.Add(v);
                        local.Add(v + 3);
                        local.Add(u);
                        local.Add(v + 3);
                        local.Add(u + 3);
                    }
                }
                int sideCount = local.Count, end = points.Length - 3;
                local.Add(2);
                local.Add(1);
                local.Add(0);
                local.Add(end);
                local.Add(end + 1);
                local.Add(end + 2);
                var closed = local.ToArray();
                if (!check.Accept(points, closed, a.Face, b.Face))
                    return false;
                var index = new int[points.Length];
                for (int i = 0; i < 3; i++)
                {
                    index[i] = mesh.Indices[3 * a.Face + i];
                    index[end + i] = mesh.Indices[3 * b.Face + (3 - (i + shift) % 3) % 3];
                }
                for (int i = 3; i < end; i++)
                {
                    index[i] = mesh.Vertices.Length + extraVertices.Count;
                    extraVertices.Add(points[i]);
                }
                for (int i = 0; i < sideCount; i++)
                    sides.Add(index[closed[i]]);
                used.Add(a.Face);
                used.Add(b.Face);
                Union(parent, a.Group, b.Group);
                check.Record(points, closed);
                Count++;
                return true;
            }

            bool Ring(List<V3[]> rings, V3 center, V3 direction, double radius, ref V3 up)
            {
                double u = GradedProfile.Coordinate(center, axis);
                radius = Math.Min(radius, Math.Min(u - left, right - u) * .85);
                if (host != null)
                    radius = Math.Min(radius, .8 * host.UnsignedDistance(center));
                radius = Math.Min(radius, .8 * material.UnsignedDistance(center));
                if (radius <= 0)
                    return false;
                up = V3.Minus(up, Scale(direction, V3.Dot(direction, up)));
                if (Length(up) < 1e-9)
                    up = Math.Abs(direction.X) < .8 ? V3.Cross(direction, new V3(1, 0, 0)) : V3.Cross(direction, new V3(0, 1, 0));
                up = Scale(up, 1 / Length(up));
                V3 across = V3.Cross(direction, up);
                var tri = new V3[3];
                for (int j = 0; j < 3; j++)
                {
                    double angle = j * (2 * Math.PI / 3);
                    tri[j] = Stl(Sum(center, Sum(Scale(up, radius * Math.Cos(angle)), Scale(across, radius * Math.Sin(angle)))));
                }
                int shift = Align(rings[rings.Count - 1], tri);
                rings.Add(new[] { tri[shift], tri[(shift + 1) % 3], tri[(shift + 2) % 3] });
                return true;
            }

            static int Align(V3[] first, V3[] next)
            {
                double best = double.PositiveInfinity;
                int index = 0;
                for (int shift = 0; shift < 3; shift++)
                {
                    double value = 0;
                    for (int j = 0; j < 3; j++)
                        value += Squared(V3.Minus(first[j], next[(shift + j) % 3]));
                    if (value < best)
                    {
                        best = value;
                        index = shift;
                    }
                }
                return index;
            }
        }
    }
}
