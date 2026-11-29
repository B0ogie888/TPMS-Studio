using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    public static partial class Geometry
    {
        private sealed partial class Builder
        {
            // Clip each consistently oriented grid tetrahedron to the solid first. Shared polygon
            // faces use the same smallest-ID diagonal on both sides. The existing two-isovalue
            // mesher can then preserve thin sheets even if no original sample lies inside the wall.
            private readonly int[] originalTet = new int[4], polygon = new int[6], inside = new int[4],
                                   outside = new int[4];
            private static readonly int[] OrientedFaces = { 1, 2, 3, 0, 3, 2, 0, 1, 3, 0, 2, 1 };
            private double[] boundary;
            private byte[] boxSides;
            private int nextNode;
            private readonly Dictionary<long, int> boundaryNodes =
                new Dictionary<long, int>(EdgeKeyComparer.Instance);
            private readonly Dictionary<FaceKey, FaceKey> coincidentFaces = new Dictionary<FaceKey, FaceKey>();

            private struct FaceKey : IEquatable<FaceKey>
            {
                internal int A, B, C;
                internal FaceKey(int a, int b, int c)
                {
                    A = a;
                    B = b;
                    C = c;
                }
                public bool Equals(FaceKey other)
                {
                    return A == other.A && B == other.B && C == other.C;
                }
                public override bool Equals(object other)
                {
                    return other is FaceKey && Equals((FaceKey)other);
                }
                public override int GetHashCode()
                {
                    unchecked
                    {
                        return (A * 397 ^ B) * 397 ^ C;
                    }
                }
            }
            private static double LocalSpacing(double[] axis, int i)
            {
                double before = i == 0 ? double.PositiveInfinity : axis[i] - axis[i - 1];
                double after = i == axis.Length - 1 ? double.PositiveInfinity : axis[i + 1] - axis[i];
                return Math.Min(before, after);
            }

            private bool HasNeighborOnSide(double[] distances, int i, int x, int y, int z, int sign, double tolerance)
            {
                return (x > 0  && sign * distances[i - 1] > tolerance) ||
                       (x < nx && sign * distances[i + 1] > tolerance) ||
                       (y > 0  && sign * distances[i - strideY] > tolerance) ||
                       (y < ny && sign * distances[i + strideY] > tolerance) ||
                       (z > 0  && sign * distances[i - strideZ] > tolerance) ||
                       (z < nz && sign * distances[i + strideZ] > tolerance);
            }

            private bool AtStlPrecision(double[] distances, int i, int x, int y, int z)
            {
                double distance = Math.Abs(distances[i]);
                if (distance == 0) return false;
                // A cut a few float32 units from a grid corner can create a long triangle
                // only one ULP wide further along the sheet. Its rounded sides can cross.
                double scale = Math.Max(spec.Period / spec.Samples,
                                        Math.Max(Math.Abs(ax.P[x]), Math.Max(Math.Abs(ay.P[y]), Math.Abs(az.P[z]))));
                double tolerance = 8 * 1.1920928955078125e-7 * scale;
                if (distance > tolerance) return false;
                // Smaller adaptive cells retain their own resolution. Preserve an isolated
                // interior or exterior witness, including single-node components and cavities.
                double step = Math.Min(LocalSpacing(ax.P, x), Math.Min(LocalSpacing(ay.P, y), LocalSpacing(az.P, z)));
                tolerance = Math.Min(tolerance, .001 * step);
                return distance <= tolerance && HasNeighborOnSide(distances, i, x, y, z, -1, tolerance) &&
                       HasNeighborOnSide(distances, i, x, y, z, 1, tolerance);
            }

            private MeshData RunSolid(SolidDomain solid)
            {
                double[] sampled = adaptiveBoundary ?? solid.Sample(ax.P, ay.P, az.P, cancel);
                boundary = sampled;
                nextNode = strideZ * (nz + 1);
                boxSides = new byte[nextNode];
                for (int z = 0; z <= nz; z++)
                    for (int y = 0; y <= ny; y++)
                        for (int x = 0; x <= nx; x++)
                        {
                            int i = z * strideZ + y * strideY + x;
                            boxSides[i] = (byte)((x == 0 ? 1 : 0) | (x == nx ? 2 : 0) | (y == 0 ? 4 : 0) |
                                                 (y == ny ? 8 : 0) | (z == 0 ? 16 : 0) | (z == nz ? 32 : 0));
                            // Snapping toward zero is safe only from the material side.
                            if (sampled[i] < 0 && AtStlPrecision(sampled, i, x, y, z))
                            {
                                if (boundary == sampled) boundary = (double[])sampled.Clone();
                                boundary[i] = 0;
                            }
                        }
                for (int z = 0; z < nz; z++)
                {
                    for (int y = 0; y < ny; y++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int x = 0; x < nx; x++)
                        {
                            bool reserve = false;
                            if (blocks != null && !ActiveBlock(x,y,z))
                            {
                                reserve=preserveCutOrder[(z/2*blocksY+y/2)*blocksX+x/2];
                                if (!reserve) continue;
                            }
                            int a = z * strideZ + y * strideY + x;
                            corners[0] = a;
                            corners[1] = a + 1;
                            corners[2] = a + strideY;
                            corners[3] = corners[2] + 1;
                            for (int j = 0; j < 4; j++)
                                corners[j + 4] = corners[j] + strideZ;
                            if (reserve) { ReserveCutEdges(); continue; }
                            for (int j = 0; j < Cells.Length; j += 4)
                            {
                                for (int m = 0; m < 4; m++)
                                    originalTet[m] = corners[Cells[j + m]];
                                ClipDomainTet(solid);
                            }
                        }
                    }
                    if (blocks != null) FinishLocalLayer(z);
                }
                foreach (var item in coincidentFaces.Values)
                    CapTriangle(item.A, item.B, item.C);
                if (indices.Count == 0 && !forMeasurement)
                    throw new ArgumentException("В объём STL не попала структура. Проверьте период и увеличьте " +
                                                "детализацию для малых элементов.");
                var mesh = new MeshData { Vertices = vertices.ToArray(), Indices = indices.ToArray() };
                if (PrecisionLoss && mesh.Indices.Length > 0)
                {
                    // On a clipped sliver float32 can identify two points. The zero-area face
                    // is already absent. Accept the weld only if the exported surface is still
                    // a closed, oriented manifold, including at each merged vertex.
                    PrecisionLoss = !SolidMeshPrecision.TryWeld(ref mesh, cancel);
                    if (PrecisionLoss && !forMeasurement)
                        throw new ArgumentException("После округления в STL поверхность разомкнулась. Измените " +
                                                    "детализацию или сместите тело ближе к началу координат.");
                }
                mesh.PendingSolidCheck = true;
                return mesh;
            }

            private void ClipDomainTet(SolidDomain solid)
            {
                int nIn = 0, nOut = 0, negative = 0, permutations = 0;
                for (int i = 0; i < 4; i++)
                {
                    int v = originalTet[i];
                    if (boundary[v] <= 0)
                    {
                        inside[nIn++] = v;
                        permutations += nOut;
                        if (boundary[v] < 0)
                            negative++;
                    }
                    else
                        outside[nOut++] = v;
                }
                if (nIn == 0 || (negative == 0 && nOut > 0))
                    return;
                if (nOut == 0)
                {
                    // Non-coplanar nodes can all lie on different faces at a sharp corner.
                    if (negative == 0)
                    {
                        V3 center = new V3();
                        for (int i = 0; i < 4; i++)
                        {
                            V3 p = NodePosition(originalTet[i]);
                            center.X += p.X * .25;
                            center.Y += p.Y * .25;
                            center.Z += p.Z * .25;
                        }
                        if (!solid.Contains(center))
                            return;
                    }
                    PlateTetrahedron(originalTet[0], originalTet[1], originalTet[2], originalTet[3], false);
                    for (int i = 0; i < 12; i += 3)
                    {
                        int a = originalTet[OrientedFaces[i]], b = originalTet[OrientedFaces[i + 1]],
                            c = originalTet[OrientedFaces[i + 2]];
                        if (boundary[a] == 0 && boundary[b] == 0 && boundary[c] == 0)
                            ToggleBoundaryFace(a, b, c);
                        else if ((boxSides[a] & boxSides[b] & boxSides[c]) != 0)
                            CapTriangle(a, b, c);
                    }
                    return;
                }
                int anchor = inside[0];
                for (int i = 1; i < nIn; i++)
                    anchor = Math.Min(anchor, inside[i]);
                for (int i = 0; i < 12; i += 3)
                {
                    int a = originalTet[OrientedFaces[i]], b = originalTet[OrientedFaces[i + 1]],
                        c = originalTet[OrientedFaces[i + 2]];
                    int count = 0;
                    ClipDomainEdge(a, b, ref count);
                    ClipDomainEdge(b, c, ref count);
                    ClipDomainEdge(c, a, ref count);
                    EmitPolygon(anchor, count, (boxSides[a] & boxSides[b] & boxSides[c]) != 0);
                }
                int cornersInFace = 0;
                if (nIn == 2)
                {
                    Append(DomainIntersection(inside[0], outside[0]), ref cornersInFace);
                    Append(DomainIntersection(inside[0], outside[1]), ref cornersInFace);
                    Append(DomainIntersection(inside[1], outside[1]), ref cornersInFace);
                    Append(DomainIntersection(inside[1], outside[0]), ref cornersInFace);
                }
                else
                {
                    int single = nIn == 1 ? inside[0] : outside[0];
                    int[] other = nIn == 1 ? outside : inside;
                    for (int i = 0; i < 3; i++)
                        Append(DomainIntersection(single, other[i]), ref cornersInFace);
                }
                if ((permutations & 1) != 0)
                    Array.Reverse(polygon, 0, cornersInFace);
                EmitPolygon(anchor, cornersInFace, true);
            }
            private void ToggleBoundaryFace(int a, int b, int c)
            {
                int lo = Math.Min(a, Math.Min(b, c)), hi = Math.Max(a, Math.Max(b, c));
                var key = new FaceKey(lo, a + b + c - lo - hi, hi);
                if (!coincidentFaces.Remove(key))
                    coincidentFaces.Add(key, new FaceKey(a, b, c));
            }
            private void Append(int v, ref int count)
            {
                for (int i = 0; i < count; i++)
                    if (polygon[i] == v)
                        return;
                polygon[count++] = v;
            }
            private void ClipDomainEdge(int a, int b, ref int count)
            {
                if (boundary[a] <= 0)
                    Append(a, ref count);
                if ((boundary[a] < 0 && boundary[b] > 0) || (boundary[b] < 0 && boundary[a] > 0))
                    Append(DomainIntersection(a, b), ref count);
            }
            private int DomainIntersection(int a, int b)
            {
                if (boundary[a] == 0)
                    return a;
                if (boundary[b] == 0)
                    return b;
                if (a > b)
                {
                    int t = a;
                    a = b;
                    b = t;
                }
                long key = ((long)a << 32) | (uint)b;
                int index;
                if (boundaryNodes.TryGetValue(key, out index))
                {
                    if (index>=0) return index;
                    index=~index;
                }
                else index = nextNode++;
                double f = boundary[a] / (boundary[a] - boundary[b]);
                if (index >= field.Length)
                {
                    int capacity = Math.Max(index + 64, index * 2);
                    Array.Resize(ref field, capacity);
                    Array.Resize(ref nodes, capacity - implicitNodeCount);
                }
                V3 u = NodePosition(a), v = NodePosition(b);
                nodes[index - implicitNodeCount] = new V3(u.X + f * (v.X - u.X), u.Y + f * (v.Y - u.Y), u.Z + f * (v.Z - u.Z));
                double value = InterpolateDomainField(index, a, b, f);
                if (value == half || value == -half)
                    value += half * 1e-12;
                field[index] = value;
                boundaryNodes[key] = index;
                return index;
            }
            private void EmitPolygon(int anchor, int count, bool cap)
            {
                if (count < 3)
                    return;
                int first = 0;
                bool hasAnchor = false;
                for (int i = 0; i < count; i++)
                {
                    if (polygon[i] < polygon[first])
                        first = i;
                    if (polygon[i] == anchor)
                        hasAnchor = true;
                }
                int a = polygon[first];
                for (int i = 1; i < count - 1; i++)
                {
                    int b = polygon[(first + i) % count], c = polygon[(first + i + 1) % count];
                    if (!hasAnchor)
                        PlateTetrahedron(anchor, a, b, c, false);
                    if (cap)
                        CapTriangle(a, b, c);
                }
            }
        }
    }
}
