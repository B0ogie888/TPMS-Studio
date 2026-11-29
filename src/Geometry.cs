using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace TpmsStudio
{
    public enum SurfaceKind { Gyroid, Diamond, SchwarzP, Neovius, IWP, FischerKochS, FRD, SplitP, Lidinoid, I2Y, SchwarzCLP, PMY }

    public sealed class Spec
    {
        public SurfaceKind Kind;
        public double XMin, XMax, YMin, YMax, ZMin, ZMax;
        public double Period, Thickness;
        public int Samples;
        public bool LocalRefinement;

        internal Spec WithThickness(double thickness)
        {
            var copy = (Spec)MemberwiseClone();
            copy.Thickness = thickness;
            return copy;
        }
    }

    public struct V3
    {
        public double X, Y, Z;
        public V3(double x, double y, double z) { X = x; Y = y; Z = z; }
        internal static V3 Minus(V3 a, V3 b) { return new V3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        internal static V3 Cross(V3 a, V3 b)
        {
            return new V3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }
        internal static double Dot(V3 a, V3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }
    }

    internal sealed class EdgeKeyComparer : IEqualityComparer<long>
    {
        internal static readonly EdgeKeyComparer Instance = new EdgeKeyComparer();
        public bool Equals(long a, long b) { return a == b; }
        public int GetHashCode(long key)
        {
            // Consecutive mesh IDs otherwise collide frequently with Int64's high XOR low hash.
            unchecked { return (int)(key >> 32) * 16777619 ^ (int)key; }
        }
    }

    public sealed class MeshData
    {
        public V3[] Vertices;
        public int[] Indices;
        public MeshRefinementStats Refinement { get; internal set; }
        internal volatile bool PendingSolidCheck;
    }

    public static partial class Geometry
    {
        private const int CellLimit = 200000;
        internal const double MinimumWallMm = 0.01;
        internal const double MaximumWallFraction = 0.45;

        private static void ValidateAxis(double min, double max)
        {
            if (!(min >= -1000 && max <= 1000 && min < max))
                throw new ArgumentException("Границы должны лежать в диапазоне ±1000 мм. Конечная координата должна быть больше начальной.");
            if ((float)min == (float)max)
                throw new ArgumentException("Расстояние между плоскостями слишком мало для точности STL.");
        }

        private static int Steps(double min, double max, Spec s, double? period = null)
        {
            return Math.Max(1, (int)Math.Ceiling((max - min) * s.Samples / (period ?? s.Period)));
        }

        private static long CellCount(Spec s, double period)
        {
            return (long)Steps(s.XMin, s.XMax, s, period) * Steps(s.YMin, s.YMax, s, period) *
                Steps(s.ZMin, s.ZMax, s, period);
        }

        private static string GridBudgetMessage(Spec s)
        {
            const string message = "Сетка габаритов превышает 200 000 ячеек. ";
            double low = s.Period, high = 200;
            if (CellCount(s, high) > CellLimit)
                return message + "Уменьшите габариты или выберите более низкую детализацию.";
            for (int i = 0; i < 32; i++)
            {
                double mid = (low + high) / 2;
                if (CellCount(s, mid) <= CellLimit) high = mid;
                else low = mid;
            }
            double period = Math.Ceiling(high * 100) / 100;
            return message + String.Format(System.Globalization.CultureInfo.GetCultureInfo("ru-RU"),
                "При текущей детализации задайте период от {0:0.##} мм или выберите более низкую детализацию.", period);
        }

        public static void Validate(Spec s)
        {
            if (s == null) throw new ArgumentNullException("s");
            if (!Enum.IsDefined(typeof(SurfaceKind), s.Kind)) throw new ArgumentException("Выберите тип поверхности.");
            ValidateAxis(s.XMin, s.XMax);
            ValidateAxis(s.YMin, s.YMax);
            ValidateAxis(s.ZMin, s.ZMax);
            if (!(s.Period >= 0.1 && s.Period <= 200))
                throw new ArgumentException("Период должен составлять от 0,1 до 200 мм.");
            if (!(s.Thickness >= MinimumWallMm && s.Thickness <= MaximumWallFraction * s.Period))
                throw new ArgumentException("Толщина должна составлять от 0,01 мм до 45% периода.");
            if (s.Samples < 8 || s.Samples > 64)
                throw new ArgumentException("Допустимое число отсчётов на период — от 8 до 64.");
            if (CellCount(s, s.Period) > CellLimit)
                throw new ArgumentException(GridBudgetMessage(s));
        }

        public static MeshData Build(Spec s, CancellationToken token)
        {
            return Build(s, null, token);
        }

        public static MeshData Build(Spec s, Plate plate, CancellationToken token)
        {
            bool exportable;
            var mesh = BuildCore(s, plate, token, false, out exportable);
            PrepareSolidOutput(mesh, token);
            return mesh;
        }

        // A clipped zero-area triangle contributes no volume. Intermediate trials may
        // measure such a band, but only a fully exportable mesh can become the result.
        internal static MeshData BuildCore(Spec s, Plate plate, CancellationToken token, bool forMeasurement,
            out bool exportable, GradedWall wall = null, MorphField morph = null, DepthWall depth = null)
        {
            Validate(s);
            if (plate != null && (s.XMin != plate.XMin || s.YMin != plate.YMin || s.ZMin != plate.ZMin ||
                s.XMax != plate.XMax || s.YMax != plate.YMax || s.ZMax != plate.ZMax))
                throw new ArgumentException("Границы области должны соответствовать импортированной детали.");
            token.ThrowIfCancellationRequested();
            var builder = new Builder(s, token, plate, forMeasurement, wall, morph, depth);
            MeshData mesh = plate == null || plate.IsSolid ? builder.Run(plate == null ? null : plate.Solid) : builder.RunPlate();
            mesh.Refinement = builder.Refinement;
            exportable = mesh.Indices.Length > 0 && !builder.PrecisionLoss;
            return mesh;
        }

        // Models are always expressed in millimetres. Binary STL coordinates use single precision.
        public static void WriteStl(MeshData mesh, string path)
        {
            WriteStl(mesh, path, CancellationToken.None);
        }

        internal static void WriteStl(MeshData mesh, string path, CancellationToken token)
        {
            if (mesh == null || mesh.Vertices == null || mesh.Indices == null || mesh.Indices.Length == 0 ||
                mesh.Indices.Length % 3 != 0) throw new ArgumentException("Нет готовой треугольной сетки для экспорта.");
            token.ThrowIfCancellationRequested();
            PrepareSolidOutput(mesh, token);
            string fullPath = Path.GetFullPath(path);
            string temporary = Path.Combine(Path.GetDirectoryName(fullPath), ".tpms-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                using (var writer = new BinaryWriter(stream))
                {
                    var header = new byte[80];
                    byte[] label = System.Text.Encoding.ASCII.GetBytes("TPMS Studio | Material specimen | Dimensions in mm");
                    Array.Copy(label, header, label.Length);
                    writer.Write(header);
                    writer.Write((uint)(mesh.Indices.Length / 3));
                    for (int i = 0; i < mesh.Indices.Length; i += 3)
                    {
                        if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                        V3 a = mesh.Vertices[mesh.Indices[i]], b = mesh.Vertices[mesh.Indices[i + 1]], c = mesh.Vertices[mesh.Indices[i + 2]];
                        V3 n = V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
                        double length = Math.Sqrt(V3.Dot(n, n));
                        if (length == 0) throw new InvalidDataException("Обнаружен треугольник нулевой площади.");
                        WritePoint(writer, new V3(n.X / length, n.Y / length, n.Z / length));
                        WritePoint(writer, a);
                        WritePoint(writer, b);
                        WritePoint(writer, c);
                        writer.Write((ushort)0);
                    }
                }
                token.ThrowIfCancellationRequested();
                if (File.Exists(fullPath)) File.Replace(temporary, fullPath, null);
                else File.Move(temporary, fullPath);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void WritePoint(BinaryWriter writer, V3 p)
        {
            writer.Write((float)p.X); writer.Write((float)p.Y); writer.Write((float)p.Z);
        }

        // Inputs are sine/cosine of the phases 2π(x,y,z)/Period. The gradient is with
        // respect to those phases. Both planar and 3D meshes use the same physical offset.
        internal static double EvaluateField(SurfaceKind kind, double sx, double sy, double sz,
            double cx, double cy, double cz, out V3 gradient)
        {
            double f, gx, gy, gz;
            switch (kind)
            {
                case SurfaceKind.Gyroid:
                    f = sx * cy + sy * cz + sz * cx;
                    gx = cx * cy - sz * sx; gy = cy * cz - sx * sy; gz = cz * cx - sy * sz;
                    break;
                case SurfaceKind.Diamond:
                    f = sx * sy * sz + sx * cy * cz + cx * sy * cz + cx * cy * sz;
                    gx = cx * sy * sz + cx * cy * cz - sx * sy * cz - sx * cy * sz;
                    gy = sx * cy * sz - sx * sy * cz + cx * cy * cz - cx * sy * sz;
                    gz = sx * sy * cz - sx * cy * sz - cx * sy * sz + cx * cy * cz;
                    break;
                case SurfaceKind.Neovius:
                    f = 3 * (cx + cy + cz) + 4 * cx * cy * cz;
                    gx = -sx * (3 + 4 * cy * cz);
                    gy = -sy * (3 + 4 * cx * cz);
                    gz = -sz * (3 + 4 * cx * cy);
                    break;
                case SurfaceKind.IWP:
                    // cos(2u) = 2 cos²(u) - 1 allows reuse of the sampled cosines.
                    f = 2 * (cx * cy + cy * cz + cz * cx) - 2 * (cx * cx + cy * cy + cz * cz) + 3;
                    gx = 2 * sx * (2 * cx - cy - cz);
                    gy = 2 * sy * (2 * cy - cx - cz);
                    gz = 2 * sz * (2 * cz - cx - cy);
                    break;
                case SurfaceKind.FischerKochS:
                {
                    // Cyclic second harmonics, Eq. (2), doi:10.3390/en17030688.
                    double c2x = 2 * cx * cx - 1, c2y = 2 * cy * cy - 1, c2z = 2 * cz * cz - 1;
                    double s2x = 2 * sx * cx, s2y = 2 * sy * cy, s2z = 2 * sz * cz;
                    f = c2x * sy * cz + c2y * sz * cx + c2z * sx * cy;
                    gx = -2 * s2x * sy * cz - c2y * sz * sx + c2z * cx * cy;
                    gy = c2x * cy * cz - 2 * s2y * sz * cx - c2z * sx * sy;
                    gz = -c2x * sy * sz + c2y * cz * cx - 2 * s2z * sx * cy;
                    break;
                }
                case SurfaceKind.FRD:
                {
                    // Eq. (3), doi:10.3390/ma19122669, uses 4 as the coefficient of cx * cy * cz.
                    double c2x = 2 * cx * cx - 1, c2y = 2 * cy * cy - 1, c2z = 2 * cz * cz - 1;
                    f = 4 * cx * cy * cz - (c2x * c2y + c2y * c2z + c2z * c2x);
                    gx = 4 * sx * (cx * (c2y + c2z) - cy * cz);
                    gy = 4 * sy * (cy * (c2z + c2x) - cz * cx);
                    gz = 4 * sz * (cz * (c2x + c2y) - cx * cy);
                    break;
                }
                case SurfaceKind.SchwarzP:
                    f = cx + cy + cz; gx = -sx; gy = -sy; gz = -sz;
                    break;
                case SurfaceKind.SchwarzCLP:
                {
                    // CLP mid-surface with c=0, Liu et al., doi:10.1016/j.ijsolstr.2026.113963.
                    double s2x = 2*sx*cx, c2x = 2*cx*cx-1;
                    f = sy*sz - .3*s2x*cy*cz;
                    gx = -.6*c2x*cy*cz;
                    gy = cy*sz + .3*s2x*sy*cz;
                    gz = sy*cz + .3*s2x*cy*sz;
                    break;
                }
                case SurfaceKind.PMY:
                {
                    // Sheet PMY, Table 1 of DiReda et al., doi:10.1016/j.jeurceramsoc.2023.11.001.
                    double s2x = 2*sx*cx, s2y = 2*sy*cy, s2z = 2*sz*cz;
                    f = 2*cx*cy*cz + s2x*sy + s2y*sz + s2z*sx;
                    gx = -2*sx*cy*cz + 2*(2*cx*cx-1)*sy + s2z*cx;
                    gy = -2*cx*sy*cz + 2*(2*cy*cy-1)*sz + s2x*cy;
                    gz = -2*cx*cy*sz + 2*(2*cz*cz-1)*sx + s2y*cz;
                    break;
                }
                case SurfaceKind.SplitP:
                case SurfaceKind.Lidinoid:
                case SurfaceKind.I2Y:
                {
                    // Split-P and Lidinoid: Table 1, PMC12477579. I2-Y**: LattGen,
                    // Table A.1 (doi:10.1016/j.simpa.2024.100665). The latter field is
                    // negated as a whole to align its mixed harmonic with Lidinoid for morphing.
                    double mixed = 1, paired = 1, single = 0, offset = 0;
                    if (kind == SurfaceKind.SplitP) { mixed = 1.1; paired = .2; single = .4; }
                    else if (kind == SurfaceKind.I2Y) mixed = 2;
                    else offset = .3;
                    double s2x = 2*sx*cx, s2y = 2*sy*cy, s2z = 2*sz*cz;
                    double c2x = 2*cx*cx - 1, c2y = 2*cy*cy - 1, c2z = 2*cz*cz - 1;
                    f = mixed*(s2x*cy*sz + s2y*cz*sx + s2z*cx*sy)
                      - paired*(c2x*c2y + c2y*c2z + c2z*c2x)
                      - single*(c2x + c2y + c2z) + offset;
                    gx = mixed*(2*c2x*cy*sz + s2y*cz*cx - s2z*sx*sy) + 2*s2x*(paired*(c2y+c2z) + single);
                    gy = mixed*(2*c2y*cz*sx + s2z*cx*cy - s2x*sy*sz) + 2*s2y*(paired*(c2z+c2x) + single);
                    gz = mixed*(2*c2z*cx*sy + s2x*cy*cz - s2y*sz*sx) + 2*s2z*(paired*(c2x+c2y) + single);
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException("kind");
            }
            gradient = new V3(gx, gy, gz);
            return f;
        }

        private sealed class Axis
        {
            internal readonly double[] P, Sin, Cos;
            internal static double[] Coordinates(double min, double max, int steps)
            {
                var p = new double[steps + 1];
                for (int i = 0; i <= steps; i++)
                    p[i] = i == steps ? max : min + (max - min) * i / steps;
                return p;
            }

            internal Axis(double[] coordinates, double k)
            {
                P = coordinates; Sin = new double[P.Length]; Cos = new double[P.Length];
                for (int i = 0; i < P.Length; i++)
                {
                    Sin[i] = Math.Sin(k * P[i]); Cos[i] = Math.Cos(k * P[i]);
                }
            }
        }

        private sealed partial class Builder
        {
            private readonly bool forMeasurement;
            internal bool PrecisionLoss { get; private set; }
            private readonly Spec spec;
            private readonly CancellationToken cancel;
            private readonly int nx, ny, nz, strideY, strideZ;
            private readonly Axis ax, ay, az;
            private readonly Plate.PlanarGrid plateGrid;
            private readonly double k, half, edgeMargin;
            private readonly GradedWall gradedWall;
            private readonly MorphField morphField;
            private readonly DepthWall depthWall;
            private double[] localHalf;
            private double[] field;
            private V3[] nodes;
            private readonly int implicitNodeCount;
            private readonly List<V3> vertices = new List<V3>();
            private readonly List<int> indices = new List<int>();
            private readonly Dictionary<long, int> cache = new Dictionary<long, int>();
            private readonly int[] corners = new int[8], tet = new int[4], below = new int[4], above = new int[4], face = new int[8];

            // Freudenthal subdivision. Adjacent cubes choose the same diagonal on their shared face.
            private static readonly int[] Cells = { 0,1,3,7, 0,5,1,7, 0,3,2,7, 0,2,6,7, 0,4,5,7, 0,6,4,7 };

            internal Builder(Spec s, CancellationToken token, Plate plate, bool forMeasurement, GradedWall wall, MorphField morph, DepthWall depth)
            {
                this.forMeasurement = forMeasurement;
                gradedWall = wall;
                morphField = morph;
                depthWall = depth;
                spec = s; cancel = token;
                var xs = Axis.Coordinates(s.XMin, s.XMax, Steps(s.XMin, s.XMax, s));
                var ys = Axis.Coordinates(s.YMin, s.YMax, Steps(s.YMin, s.YMax, s));
                var zs = Axis.Coordinates(s.ZMin, s.ZMax, Steps(s.ZMin, s.ZMax, s));
                if (plate != null && plate.IsSolid)
                    plate.Solid.RefineSmallShells(ref xs, ref ys, ref zs, CellLimit, token);
                nx = xs.Length - 1; ny = ys.Length - 1; nz = zs.Length - 1;
                strideY = nx + 1; strideZ = strideY * (ny + 1);
                k = 2 * Math.PI / s.Period; half = 0.5 * s.Thickness;
                if (plate != null && !plate.IsSolid)
                {
                    plateGrid = new Plate.PlanarGrid(plate, s.Period/s.Samples, nz, CellLimit);
                    zs = Axis.Coordinates(plateGrid.ZMin, plateGrid.ZMax, nz);
                }
                ax = new Axis(xs, k); ay = new Axis(ys, k); az = new Axis(zs, k);
                edgeMargin = Math.Max(1e-10, Math.Max(PrecisionMargin(s.XMin, s.XMax, nx),
                    Math.Max(PrecisionMargin(s.YMin, s.YMax, ny), PrecisionMargin(s.ZMin, s.ZMax, nz))));
                if (edgeMargin > 0.05)
                    throw new ArgumentException("При этих координатах точности STL недостаточно. Сместите область ближе к началу координат или увеличьте её размеры.");
                int sliceCount = plateGrid == null ? strideZ : plateGrid.Points.Count;
                int capacity = sliceCount * (nz + 1);
                if (s.LocalRefinement && plate != null && plate.IsSolid)
                {
                    adaptiveBoundary = plate.Solid.Sample(xs,ys,zs,token,true);
                    capacity += CountDomainCrossings(adaptiveBoundary);
                }
                // A rectangular or extruded grid already holds every coordinate in
                // its axes or footprint. Only new STL edge cuts need explicit positions.
                implicitNodeCount = s.LocalRefinement ? sliceCount * (nz + 1) : 0;
                field = new double[capacity]; nodes = new V3[capacity - implicitNodeCount];
                if (wall != null || morph != null || depth != null) localHalf = new double[field.Length];
            }

            private static double PrecisionMargin(double min, double max, int steps)
            {
                return 8 * 1.1920928955078125e-7 * Math.Max(Math.Abs(min), Math.Abs(max)) * steps / (max - min);
            }

            private double Distance(int x, int y, int z)
            {
                var point = new V3(ax.P[x], ay.P[y], az.P[z]);
                return DistanceAt(point, ax.Sin[x], ay.Sin[y], az.Sin[z], ax.Cos[x], ay.Cos[y], az.Cos[z]);
            }

            private double DistanceAt(V3 point, double sx, double sy, double sz, double cx, double cy, double cz)
            {
                if (morphField != null) return morphField.Distance(point, sx, sy, sz, cx, cy, cz);
                V3 gradient;
                double f = EvaluateField(spec.Kind, sx, sy, sz, cx, cy, cz, out gradient);
                // First-order normal offset near the nodal surface, in physical units.
                return f / (k * Math.Max(0.5, Math.Sqrt(V3.Dot(gradient, gradient))));
            }

            private void StoreSample(int index, V3 point, double distance)
            {
                if (implicitNodeCount == 0) nodes[index] = point;
                if (localHalf != null)
                {
                    localHalf[index] = .5 * (depthWall != null ? depthWall.At(index,point) :
                        morphField != null ? morphField.WallAt(point) : gradedWall.At(point));
                    distance *= half / localHalf[index];
                }
                // The same tie-breaking side is used by all incident tetrahedra.
                if (distance == half || distance == -half) distance += half * 1e-12;
                field[index] = distance;
            }

            private V3 NodePosition(int id)
            {
                if (id >= implicitNodeCount) return nodes[id - implicitNodeCount];
                if (plateGrid != null)
                {
                    int count = plateGrid.Points.Count;
                    V3 p = plateGrid.Points[id % count];
                    return new V3(p.X, p.Y, az.P[id / count]);
                }
                return new V3(ax.P[id % strideY], ay.P[id % strideZ / strideY], az.P[id / strideZ]);
            }

            private double InterpolateDomainField(int index, int a, int b, double t)
            {
                if (localHalf == null) return field[a] + t * (field[b] - field[a]);
                if (index >= localHalf.Length) Array.Resize(ref localHalf, field.Length);
                localHalf[index] = depthWall == null ? localHalf[a] + t * (localHalf[b] - localHalf[a]) :
                    .5 * depthWall.At(index,NodePosition(index));
                double first = field[a] * localHalf[a], last = field[b] * localHalf[b];
                return (first + t * (last - first)) / localHalf[index];
            }

            internal MeshData Run(SolidDomain solid)
            {
                if (spec.LocalRefinement)
                {
                    BuildRefinementPlan();
                    if (solid != null) return RunSolid(solid);
                }
                else
                for (int z = 0; z <= nz; z++)
                for (int y = 0; y <= ny; y++)
                {
                    cancel.ThrowIfCancellationRequested();
                    int baseId = z * strideZ + y * strideY;
                    for (int x = 0; x <= nx; x++)
                    {
                        double value = Distance(x, y, z);
                        StoreSample(baseId + x, new V3(ax.P[x], ay.P[y], az.P[z]), value);
                    }
                }
                if(solid!=null) return RunSolid(solid);
                for (int z = 0; z < nz; z++)
                for (int y = 0; y < ny; y++)
                for (int x = 0; x < nx; x++)
                {
                    int id = z * strideZ + y * strideY + x;
                    if ((x & 31) == 0) cancel.ThrowIfCancellationRequested();
                    if (blocks != null && !ActiveBlock(x,y,z)) continue;
                    corners[0] = id; corners[1] = id + 1; corners[2] = id + strideY; corners[3] = corners[2] + 1;
                    corners[4] = id + strideZ; corners[5] = corners[4] + 1; corners[6] = corners[4] + strideY; corners[7] = corners[6] + 1;
                    double min = field[id], max = min;
                    for (int i = 1; i < 8; i++)
                    {
                        double value = field[corners[i]];
                        min = Math.Min(min, value); max = Math.Max(max, value);
                    }
                    if (min > half || max < -half) continue;
                    bool lower = min < -half && max >= -half, upper = min < half && max >= half;
                    if (lower || upper)
                    for (int t = 0; t < Cells.Length; t += 4)
                    {
                        for (int j = 0; j < 4; j++) tet[j] = corners[Cells[t + j]];
                        if (lower) IsoFace(-half, 0);
                        if (upper) IsoFace(half, 1);
                    }
                    if (x == 0) CapQuad(0, 4, 6, 2);
                    if (x == nx - 1) CapQuad(1, 3, 7, 5);
                    if (y == 0) CapQuad(0, 1, 5, 4);
                    if (y == ny - 1) CapQuad(2, 6, 7, 3);
                    if (z == 0) CapQuad(0, 2, 3, 1);
                    if (z == nz - 1) CapQuad(4, 5, 7, 6);
                }
                if (indices.Count == 0 && !forMeasurement)
                    throw new ArgumentException("В выбранную область не попала поверхность. Измените границы, период или детализацию.");
                return new MeshData { Vertices = vertices.ToArray(), Indices = indices.ToArray() };
            }

            internal MeshData RunPlate()
            {
                int count = plateGrid.Points.Count;
                if (spec.LocalRefinement) Refinement = new MeshRefinementStats {
                    MinStepMm = double.PositiveInfinity, SampledNodes = count*(nz+1) };
                for (int i = 0; i < count; i++)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    V3 p = plateGrid.Points[i];
                    double sx = Math.Sin(k*p.X), cx = Math.Cos(k*p.X);
                    double sy = Math.Sin(k*p.Y), cy = Math.Cos(k*p.Y);
                    for (int z = 0; z <= nz; z++)
                    {
                        var point = new V3(p.X, p.Y, az.P[z]);
                        double value = DistanceAt(point, sx, sy, az.Sin[z], cx, cy, az.Cos[z]);
                        StoreSample(z*count+i, point, value);
                    }
                }
                // Split each prism by the sorted vertex IDs. This makes adjacent prisms
                // use the same diagonal on their common quadrilateral face.
                for (int i = 0; i < plateGrid.Triangles.Count; i += 3)
                {
                    if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
                    int a=plateGrid.Triangles[i], b=plateGrid.Triangles[i+1], c=plateGrid.Triangles[i+2];
                    CapTriangle(a,c,b);
                    CapTriangle(a+nz*count,b+nz*count,c+nz*count);
                    bool reversed=false;
                    Order(ref a,ref b,ref reversed); Order(ref b,ref c,ref reversed); Order(ref a,ref b,ref reversed);
                    for (int z=0; z<nz; z++,a+=count,b+=count,c+=count)
                    {
                        if (Refinement!=null && (z&1)==0 && !RefinePrismPair(a,b,c,count,z))
                        {
                            if (z+1<nz) { z++; a+=count; b+=count; c+=count; }
                            continue;
                        }
                        PlateTetrahedron(a,b,c,c+count,reversed);
                        PlateTetrahedron(a,b,c+count,b+count,reversed);
                        PlateTetrahedron(a,a+count,b+count,c+count,reversed);
                    }
                }
                for (int i=0; i<plateGrid.BoundaryCount; i++)
                {
                    int a=plateGrid.BoundaryStart+i;
                    int b=plateGrid.BoundaryStart+(i+1)%plateGrid.BoundaryCount;
                    for(int z=0;z<nz;z++,a+=count,b+=count)
                    {
                        if(a<b)
                        {
                            CapTriangle(a,b,b+count); CapTriangle(a,b+count,a+count);
                        }
                        else
                        {
                            CapTriangle(a,b,a+count); CapTriangle(b,b+count,a+count);
                        }
                    }
                }
                if (indices.Count == 0 && !forMeasurement)
                    throw new ArgumentException("В пластину не попала поверхность. Измените период или детализацию.");
                if (Refinement!=null && Refinement.RefinedCells==0) Refinement.MinStepMm=0;
                return new MeshData {Vertices=vertices.ToArray(),Indices=indices.ToArray()};
            }

            private static void Order(ref int a,ref int b,ref bool reversed)
            {
                if (a<=b) return;
                int swap=a; a=b; b=swap; reversed=!reversed;
            }

            private void PlateTetrahedron(int a,int b,int c,int d,bool reversed)
            {
                tet[0]=reversed ? b : a; tet[1]=reversed ? a : b; tet[2]=c; tet[3]=d;
                double lo=Math.Min(Math.Min(field[a],field[b]),Math.Min(field[c],field[d]));
                double hi=Math.Max(Math.Max(field[a],field[b]),Math.Max(field[c],field[d]));
                if (lo < -half && hi >= -half) IsoFace(-half,0);
                if (lo < half && hi >= half) IsoFace(half,1);
            }

            private void IsoFace(double level, int side)
            {
                int nl = 0, nh = 0, permutations = 0;
                for (int i = 0; i < 4; i++)
                {
                    int n = tet[i];
                    if (field[n] < level) { below[nl++] = n; permutations += nh; }
                    else above[nh++] = n;
                }
                if (nl == 0 || nh == 0) return;
                // Cells have positive signed volume. Sorting their corners by sign flips
                // orientation once per inversion, without relying on a skinny triangle's normal.
                bool reverse = ((permutations & 1) != 0) ^ (side == 0);
                if (nl == 2)
                {
                    int a = Intersection(below[0], above[0], level, side), b = Intersection(below[0], above[1], level, side);
                    int c = Intersection(below[1], above[1], level, side), d = Intersection(below[1], above[0], level, side);
                    Oriented(a, b, c, reverse); Oriented(a, c, d, reverse);
                }
                else
                {
                    int point = nl == 1 ? below[0] : above[0];
                    int[] other = nl == 1 ? above : below;
                    Oriented(Intersection(point, other[0], level, side), Intersection(point, other[1], level, side),
                             Intersection(point, other[2], level, side), reverse);
                }
            }

            private void CapQuad(int a, int b, int c, int d)
            {
                CapTriangle(corners[a], corners[b], corners[c]);
                CapTriangle(corners[a], corners[c], corners[d]);
            }

            // Clip a triangle on the specimen boundary to the band between the two level sets.
            private void CapTriangle(int a, int b, int c)
            {
                int count = 0;
                CapEdge(a, b, ref count); CapEdge(b, c, ref count); CapEdge(c, a, ref count);
                for (int i = 1; i + 1 < count; i++) Triangle(face[0], face[i], face[i + 1]);
            }

            private void CapEdge(int a, int b, ref int count)
            {
                double va = field[a], vb = field[b];
                if (va >= -half && va <= half) face[count++] = NodeVertex(a);
                if (va < vb)
                {
                    if (va < -half && vb > -half) face[count++] = Intersection(a, b, -half, 0);
                    if (va < half && vb > half) face[count++] = Intersection(a, b, half, 1);
                }
                else
                {
                    if (va > half && vb < half) face[count++] = Intersection(a, b, half, 1);
                    if (va > -half && vb < -half) face[count++] = Intersection(a, b, -half, 0);
                }
            }

            private int Intersection(int a, int b, double level, int side)
            {
                if (b < a) { int swap = a; a = b; b = swap; }
                long key = ((long)a << 32) | ((long)b << 1) | (uint)side;
                int index;
                if (cache.TryGetValue(key, out index)) return index;
                double t;
                if (localHalf == null)
                    t = (level - field[a]) / (field[b] - field[a]);
                else
                {
                    // The signs are classified in normalized coordinates. Interpolate the
                    // physical fields distance ± localHalf so a varying wall stays conforming.
                    double da = (field[a] - level) * localHalf[a];
                    double db = (field[b] - level) * localHalf[b];
                    t = da / (da - db);
                }
                // Keep cuts distinct from the corners after conversion to 32-bit STL coordinates.
                // Both thresholds use the same monotone map, preserving their ordering on an edge.
                V3 start = NodePosition(a), end = NodePosition(b);
                double margin=edgeMargin;
                if (plateGrid != null)
                {
                    double length=Math.Max(Math.Abs(end.X-start.X),Math.Max(Math.Abs(end.Y-start.Y),Math.Abs(end.Z-start.Z)));
                    double magnitude=Math.Max(Math.Abs(start.X),Math.Max(Math.Abs(start.Y),Math.Abs(start.Z)));
                    margin=Math.Max(margin,4*1.1920928955078125e-7*magnitude/length);
                    if (margin>0.05)
                    {
                        if (!forMeasurement)
                            throw new ArgumentException("В контуре пластины есть участок за пределами точности STL. Упростите контур или сместите его ближе к нулю.");
                        PrecisionLoss = true;
                        margin = 0.05;
                    }
                }
                t = margin + (1 - 2 * margin) * t;
                V3 point = new V3(start.X + t * (end.X - start.X), start.Y + t * (end.Y - start.Y), start.Z + t * (end.Z - start.Z));
                index = vertices.Count; vertices.Add(StlPrecision(point));
                cache.Add(key, index);
                return index;
            }

            private static V3 StlPrecision(V3 p)
            {
                return new V3((float)p.X, (float)p.Y, (float)p.Z);
            }

            private int NodeVertex(int id)
            {
                long key = ((long)id << 32) | ((long)id << 1);
                int index;
                if (cache.TryGetValue(key, out index)) return index;
                index = vertices.Count;
                vertices.Add(StlPrecision(NodePosition(id))); cache.Add(key, index);
                return index;
            }

            private void Oriented(int a, int b, int c, bool reverse)
            {
                if (reverse) Triangle(a, c, b);
                else Triangle(a, b, c);
            }

            private void Triangle(int a, int b, int c)
            {
                V3 n = V3.Cross(V3.Minus(vertices[b], vertices[a]), V3.Minus(vertices[c], vertices[a]));
                if (n.X == 0 && n.Y == 0 && n.Z == 0)
                {
                    if (!forMeasurement && boundary == null)
                        throw new ArgumentException("При округлении координат для STL одна из граней выродилась. Увеличьте толщину стенки или сместите область ближе к началу координат.");
                    PrecisionLoss = true;
                    return;
                }
                indices.Add(a); indices.Add(b); indices.Add(c);
            }
        }
    }
}
