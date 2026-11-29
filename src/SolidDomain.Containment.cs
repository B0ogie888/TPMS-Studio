using System;
using System.Threading;

namespace TpmsStudio
{
    internal sealed partial class SolidDomain
    {
        // Raise the interpolated boundary field near source triangles. A point on its
        // negative side connects inside the same tetrahedron to a negative grid node.
        // Such nodes started inside the source; a positive value on the whole source
        // boundary keeps the connecting segment inside. The generation box caps its exterior planes.
        sealed class InteriorGrid
        {
            readonly SolidDomain source;
            readonly double[][] axes;
            readonly int[] strides;
            readonly double[] field, corrections;
            readonly CancellationToken token;
            double margin;

            // Clipping a convex triangle by one half-space adds at most one vertex.
            // A cell uses six half-spaces and a tetrahedron two more: at most 11 vertices.
            readonly V3[] triangle = new V3[3], slabScratch = new V3[12];
            readonly V3[] xPolygon = new V3[12], xyPolygon = new V3[12], cellPolygon = new V3[12];
            readonly V3[] firstDiagonal = new V3[16], tetraPolygon = new V3[16];

            internal InteriorGrid(SolidDomain source, double[] xs, double[] ys, double[] zs,
                                  double[] field, CancellationToken token)
            {
                this.source = source;
                this.field = field;
                this.token = token;
                axes = new[] { xs, ys, zs };
                strides = new[] { 1, xs.Length, xs.Length * ys.Length };
                corrections = new double[field.Length];
            }

            internal void Constrain()
            {
                SampleIntersectingCaps();
                double coordinateScale = 0;
                foreach (double[] axis in axes)
                    coordinateScale = Math.Max(coordinateScale, Math.Max(Math.Abs(axis[0]), Math.Abs(axis[axis.Length-1])));

                // Spatial clearance protects the final float32 STL coordinates. Convert it
                // to field units with a bound on the slope of the corrected interpolant.
                double clearance = 1.3e-6 * coordinateScale + 1e-12;
                margin = 3 * clearance;
                for (int pass = 0; pass < 5; pass++)
                {
                    for (int face = 0; face < source.FaceCount; face++)
                    {
                        if ((face & 255) == 0) token.ThrowIfCancellationRequested();
                        for (int corner = 0; corner < 3; corner++)
                            triangle[corner] = source.Point(face, corner);
                        if (SafeBoxPlane() == 0) ConstrainFace();
                    }
                    for (int node = 0; node < field.Length; node++)
                    {
                        field[node] += corrections[node];
                        if (field[node] > 0 && field[node] < 16 * clearance)
                            field[node] = 16 * clearance;
                    }
                    double required = clearance * MaximumSlope();
                    if (margin >= required) return;
                    margin = 1.5 * required;
                    Array.Clear(corrections, 0, corrections.Length);
                }
                throw new ArgumentException("Шаг сетки слишком мал для внутренней границы в координатах STL.");
            }

            // Near the meeting of two box caps, a tetrahedron can have four zero-distance
            // corners although its interior is solid. Independent zero-tet classifications
            // can then join two sheets at a diagonal only. Probe into the box at cap nodes
            // before enforcing the triangle constraints. The box itself still provides
            // the exact planar caps and ConstrainFace clips away nonplanar source features.
            void SampleIntersectingCaps()
            {
                int caps = 0;
                for (int face = 0; face < source.FaceCount && caps != 63; face++)
                {
                    if ((face & 255) == 0) token.ThrowIfCancellationRequested();
                    for (int corner = 0; corner < 3; corner++)
                        triangle[corner] = source.Point(face,corner);
                    caps |= SafeBoxPlane();
                }
                if ((caps & ~3) == 0 || (caps & ~12) == 0 || (caps & ~48) == 0) return;
                double[] x = axes[0], y = axes[1], z = axes[2];
                for (int k = 0; k < z.Length; k++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int j = 0; j < y.Length; j++)
                        for (int i = 0; i < x.Length; i++)
                        {
                            int node = i + strides[1]*j + strides[2]*k;
                            if (field[node] != 0) continue;
                            V3 probe = new V3(BoxProbe(x,i,caps), BoxProbe(y,j,caps >> 2), BoxProbe(z,k,caps >> 4));
                            if (probe.X == x[i] && probe.Y == y[j] && probe.Z == z[k]) continue;
                            field[node] = source.SignedDistance(probe);
                        }
                }
            }

            static double BoxProbe(double[] axis, int i, int caps)
            {
                if (i == 0 && (caps & 1) != 0) return axis[i] + (axis[1] - axis[i]) / 4;
                if (i == axis.Length-1 && (caps & 2) != 0) return axis[i] - (axis[i] - axis[i-1]) / 4;
                return axis[i];
            }

            int SafeBoxPlane()
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    double[] grid = axes[axis];
                    double limit = PlaneCoordinate(triangle[0], axis);
                    if (limit != grid[0] && limit != grid[grid.Length-1]) continue;
                    if (PlaneCoordinate(triangle[1], axis) != limit || PlaneCoordinate(triangle[2], axis) != limit)
                        continue;
                    // An ASCII STL may specify a plane between adjacent float32 values.
                    // The box cap itself suffices when the exported plane stays in the box.
                    double exported = (float)limit;
                    if (exported >= grid[0] && exported <= grid[grid.Length-1])
                        return (limit == grid[0] ? 1 : 2) << (axis * 2);
                }
                return 0;
            }

            double MaximumSlope()
            {
                double[] x = axes[0], y = axes[1], z = axes[2];
                double gx = 0, gy = 0, gz = 0;
                // For each ordered tetrahedron each partial derivative is the slope on
                // one of its three axis-parallel edges, including on a non-uniform grid.
                for (int k = 0; k < z.Length; k++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int j = 0; j < y.Length; j++)
                        for (int i = 0; i < x.Length; i++)
                        {
                            int node = i + strides[1]*j + strides[2]*k;
                            if (i > 0) gx = Math.Max(gx, Math.Abs(field[node] - field[node-1]) / (x[i] - x[i-1]));
                            if (j > 0) gy = Math.Max(gy, Math.Abs(field[node] - field[node-strides[1]]) / (y[j] - y[j-1]));
                            if (k > 0) gz = Math.Max(gz, Math.Abs(field[node] - field[node-strides[2]]) / (z[k] - z[k-1]));
                        }
                }
                return Math.Sqrt(gx*gx + gy*gy + gz*gz);
            }

            // Plane coordinates 0..2 are x, y, z. In unit-cell coordinates 3..5
            // are the diagonal planes x-y, y-z and z-x that separate the six tetrahedra.
            static double PlaneCoordinate(V3 p, int plane)
            {
                switch (plane)
                {
                    case 0: return p.X;
                    case 1: return p.Y;
                    case 2: return p.Z;
                    case 3: return p.X - p.Y;
                    case 4: return p.Y - p.Z;
                    default: return p.Z - p.X;
                }
            }

            static int Clip(V3[] polygon, int count, V3[] output, int plane, double level, int sign)
            {
                if (count == 0) return 0;
                int written = 0;
                V3 previous = polygon[count-1];
                double before = sign * (PlaneCoordinate(previous, plane) - level);
                for (int i = 0; i < count; i++)
                {
                    V3 current = polygon[i];
                    double after = sign * (PlaneCoordinate(current, plane) - level);
                    if ((before < 0 && after > 0) || (before > 0 && after < 0))
                    {
                        double t = before / (before - after);
                        output[written++] = new V3(previous.X + t*(current.X - previous.X),
                                                   previous.Y + t*(current.Y - previous.Y),
                                                   previous.Z + t*(current.Z - previous.Z));
                    }
                    if (after >= 0) output[written++] = current;
                    previous = current;
                    before = after;
                }
                return written;
            }

            void CellRange(V3[] polygon, int count, int axis, out int first, out int last)
            {
                double min = PlaneCoordinate(polygon[0], axis), max = min;
                for (int i = 1; i < count; i++)
                {
                    double value = PlaneCoordinate(polygon[i], axis);
                    min = Math.Min(min, value);
                    max = Math.Max(max, value);
                }
                double[] grid = axes[axis];
                // A polygon on a grid plane belongs to both adjacent closed cells.
                // Cell i accesses nodes i and i+1, so the last cell is Length-2.
                first = Math.Max(0, FirstGridIndex(grid, min) - 1);
                last = Math.Min(grid.Length - 2, PastGridIndex(grid, max) - 1);
            }

            int ClipToSlab(V3[] polygon, int count, int axis, int cell, V3[] output)
            {
                double[] grid = axes[axis];
                int clipped = Clip(polygon, count, slabScratch, axis, grid[cell], 1);
                return Clip(slabScratch, clipped, output, axis, grid[cell+1], -1);
            }

            void ConstrainFace()
            {
                int xFirst, xLast;
                CellRange(triangle, 3, 0, out xFirst, out xLast);
                for (int i = xFirst; i <= xLast; i++)
                {
                    int xCount = ClipToSlab(triangle, 3, 0, i, xPolygon);
                    if (xCount == 0) continue;
                    int yFirst, yLast;
                    CellRange(xPolygon, xCount, 1, out yFirst, out yLast);
                    for (int j = yFirst; j <= yLast; j++)
                    {
                        int xyCount = ClipToSlab(xPolygon, xCount, 1, j, xyPolygon);
                        if (xyCount == 0) continue;
                        int zFirst, zLast;
                        CellRange(xyPolygon, xyCount, 2, out zFirst, out zLast);
                        for (int k = zFirst; k <= zLast; k++)
                        {
                            token.ThrowIfCancellationRequested();
                            int count = ClipToSlab(xyPolygon, xyCount, 2, k, cellPolygon);
                            if (count > 0) ConstrainCell(i, j, k, count);
                        }
                    }
                }
            }

            void ConstrainCell(int i, int j, int k, int count)
            {
                double[] x = axes[0], y = axes[1], z = axes[2];
                for (int corner = 0; corner < count; corner++)
                {
                    V3 p = cellPolygon[corner];
                    cellPolygon[corner] = new V3((p.X - x[i]) / (x[i+1] - x[i]),
                                                 (p.Y - y[j]) / (y[j+1] - y[j]),
                                                 (p.Z - z[k]) / (z[k+1] - z[k]));
                }
                int origin = i + j*strides[1] + k*strides[2];
                for (int axis = 0; axis < 3; axis++)
                {
                    int next = (axis+1) % 3, last = (axis+2) % 3;
                    ConstrainTetrahedron(origin, count, axis, next, last);
                    ConstrainTetrahedron(origin, count, last, next, axis);
                }
            }

            static int ClipInAxisOrder(V3[] polygon, int count, V3[] output, int high, int low)
            {
                // Keep the half-space where the local coordinate on high >= the one on low.
                if (low == (high+1) % 3) return Clip(polygon, count, output, 3+high, 0, 1);
                return Clip(polygon, count, output, 3+low, 0, -1);
            }

            void ConstrainTetrahedron(int origin, int count, int high, int middle, int low)
            {
                count = ClipInAxisOrder(cellPolygon, count, firstDiagonal, high, middle);
                count = ClipInAxisOrder(firstDiagonal, count, tetraPolygon, middle, low);
                int n0 = origin, n1 = n0 + strides[high], n2 = n1 + strides[middle], n3 = n2 + strides[low];
                for (int corner = 0; corner < count; corner++)
                {
                    V3 p = tetraPolygon[corner];
                    double u = PlaneCoordinate(p, high), v = PlaneCoordinate(p, middle), w = PlaneCoordinate(p, low);
                    // For 1 >= u >= v >= w >= 0 these four barycentric weights sum to one.
                    // An affine field reaches its minimum on the clipped face at a vertex.
                    double w0 = Math.Max(0, 1-u), w1 = Math.Max(0, u-v), w2 = Math.Max(0, v-w), w3 = Math.Max(0, w);
                    double deficit = margin - (w0*field[n0] + w1*field[n1] + w2*field[n2] + w3*field[n3]);
                    if (deficit <= 0) continue;
                    // Adding scale*weight to each node raises this vertex by exactly its deficit.
                    // Taking the largest request per node satisfies all incident face vertices.
                    double scale = deficit / (w0*w0 + w1*w1 + w2*w2 + w3*w3);
                    corrections[n0] = Math.Max(corrections[n0], scale*w0);
                    corrections[n1] = Math.Max(corrections[n1], scale*w1);
                    corrections[n2] = Math.Max(corrections[n2], scale*w2);
                    corrections[n3] = Math.Max(corrections[n3], scale*w3);
                }
            }
        }
    }
}
