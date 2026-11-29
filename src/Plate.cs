using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace TpmsStudio
{
    // Flat convex extrusions retain the contour path; all other domains use their full triangle boundary.
    public sealed class Plate
    {
        internal const long MaxInputBytes = 128L * 1024 * 1024;
        // The binary STL writer uses an 84-byte header and a 50-byte record per face.
        // An export within the supported file size must fit the import index budget too.
        internal const int MaxFacets = (int)((MaxInputBytes - 84) / 50);
        readonly V3[] perimeter;
        MeshData importedFlatBoundary;
        internal readonly SolidDomain Solid;
        public bool IsSolid { get { return Solid != null; } }
        public int FaceCount { get {
            if (IsSolid) return Solid.FaceCount;
            return importedFlatBoundary == null ? 4 * perimeter.Length - 4 : importedFlatBoundary.Indices.Length / 3;
        } }
        public double VolumeMm3 { get; private set; }
        public V3[] Outline { get {
            if (IsSolid) throw new InvalidOperationException("Объёмное тело не имеет плоского контура.");
            return (V3[])perimeter.Clone();
        } }
        public MeshData BoundaryMesh { get {
            if (IsSolid) return Solid.CopyMesh();
            if (importedFlatBoundary != null)
                return new MeshData { Vertices = (V3[])importedFlatBoundary.Vertices.Clone(),
                    Indices = (int[])importedFlatBoundary.Indices.Clone() };
            int n=perimeter.Length;
            var points=new V3[2*n];
            var faces=new List<int>();
            for(int i=0;i<n;i++)
            {
                points[i]=perimeter[i]; points[i+n]=new V3(perimeter[i].X,perimeter[i].Y,ZMax);
                int j=(i+1)%n; faces.AddRange(new[]{i,j,n+j,i,n+j,n+i});
                if(i>0 && i<n-1) faces.AddRange(new[]{0,i+1,i,n,n+i,n+i+1});
            }
            return new MeshData { Vertices=points, Indices=faces.ToArray() };
        } }
        Plate(SolidDomain solid)
        {
            Solid=solid; VolumeMm3=solid.Volume;
            V3 lo=solid.Minimum, hi=solid.Maximum;
            XMin=lo.X; YMin=lo.Y; ZMin=lo.Z; XMax=hi.X; YMax=hi.Y; ZMax=hi.Z;
        }
        public double XMin { get; private set; }
        public double XMax { get; private set; }
        public double YMin { get; private set; }
        public double YMax { get; private set; }
        public double ZMin { get; private set; }
        public double ZMax { get; private set; }

        // Accepted CAD facets can deviate from the enclosing prism by this much.
        // Apply the same bound to saved outlines, which can omit the original facets.
        double RecognitionTolerance
        {
            get
            {
                double span = Math.Max(XMax-XMin, YMax-YMin);
                return Math.Min(Math.Max(1e-10, span*1e-7), (ZMax-ZMin)*1e-4);
            }
        }

        static InvalidDataException Invalid(string reason)
        {
            return new InvalidDataException(reason);
        }

        static double Cross(V3 a, V3 b, V3 p)
        {
            return (b.X - a.X) * (p.Y - a.Y) - (b.Y - a.Y) * (p.X - a.X);
        }

        static double Length(V3 a, V3 b)
        {
            double x = b.X - a.X, y = b.Y - a.Y;
            return Math.Sqrt(x*x + y*y);
        }

        static bool SameXY(V3 a, V3 b) { return a.X == b.X && a.Y == b.Y; }
        static bool ValidCoordinate(double v) { return v >= -1000 && v <= 1000; }

        static V3[] Hull(IEnumerable<V3> input)
        {
            var sorted = input.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
            var unique = new List<V3>();
            foreach (var point in sorted)
                if (unique.Count == 0 || !SameXY(unique[unique.Count-1], point)) unique.Add(point);
            if (unique.Count < 3) throw Invalid("Контур пластины должен иметь площадь.");
            var result = new List<V3>();
            foreach (var point in unique) AppendHull(result, 0, point);
            int stop = result.Count-1;
            for (int i = unique.Count-2; i >= 0; i--) AppendHull(result, stop, unique[i]);
            result.RemoveAt(result.Count-1);
            if (result.Count < 3) throw Invalid("Контур пластины вырожден.");
            if (result.Count > 2048) throw Invalid("Контур слишком подробный. Упростите внешний контур до 2048 углов.");
            return result.ToArray();
        }

        static void AppendHull(List<V3> result, int start, V3 p)
        {
            while (result.Count >= start+2 && Cross(result[result.Count-2], result[result.Count-1], p) <= 0)
                result.RemoveAt(result.Count-1);
            result.Add(p);
        }

        Plate(V3[] hull, double zMin, double zMax)
        {
            ZMin = zMin; ZMax = zMax;
            if (!ValidCoordinate(zMin) || !ValidCoordinate(zMax) || zMax <= zMin)
                throw Invalid("Проверьте координаты нижней и верхней границ пластины.");
            perimeter = hull.Select(p => new V3(p.X, p.Y, ZMin)).ToArray();
            XMin = hull.Min(p => p.X); XMax = hull.Max(p => p.X);
            YMin = hull.Min(p => p.Y); YMax = hull.Max(p => p.Y);
            for(int i=1;i<hull.Length-1;i++)
                VolumeMm3+=Cross(hull[0],hull[i],hull[i+1])*.5*(zMax-zMin);
            // Minimum distance between parallel supporting lines, independent of in-plane rotation.
            double width = double.MaxValue;
            for (int i = 0; i < hull.Length; i++)
            {
                V3 a = hull[i], b = hull[(i+1) % hull.Length];
                double side = Length(a,b), furthest = 0;
                foreach (V3 p in hull) furthest = Math.Max(furthest, Cross(a,b,p));
                width = Math.Min(width, furthest/side);
            }
            if (3*(zMax-zMin) > width * (1 + 1e-7))
                throw Invalid("Нужна плоская пластина в XY. Её толщина по Z должна быть не больше трети ширины.");
        }

        public static Plate FromOutline(V3[] outline, double zMin, double zMax)
        {
            if (outline == null || outline.Length < 3 || outline.Length > 2048)
                throw Invalid("Контур должен содержать от 3 до 2048 вершин.");
            foreach (V3 p in outline)
                if (!ValidCoordinate(p.X) || !ValidCoordinate(p.Y)) throw Invalid("Координаты должны быть в пределах ±1000 мм.");
            V3[] hull = Hull(outline);
            if (hull.Length != outline.Length) throw Invalid("Нужен один выпуклый контур без повторяющихся вершин.");
            int start = Array.FindIndex(outline, p => SameXY(p, hull[0]));
            int n = hull.Length, dir = SameXY(outline[(start+1)%n], hull[1]) ? 1 : -1;
            for (int i = 1; i < n; i++)
                if (!SameXY(outline[(start+dir*i+n)%n], hull[i])) throw Invalid("Неверный порядок вершин контура.");
            return new Plate(hull, zMin,zMax);
        }

        public static Plate FromMesh(MeshData mesh)
        {
            return FromBoundaryMesh(mesh, true);
        }

        internal static Plate FromBoundaryMesh(MeshData mesh, bool forceSolid = false, CancellationToken token = default(CancellationToken))
        {
            return CheckMesh(mesh, forceSolid, token, MaxFacets * 3, null);
        }

        // Generated output is constrained by the computation grid, independently of file import limits.
        internal static SolidDomain InspectOutput(MeshData mesh, CancellationToken token, HashSet<int> contacts)
        {
            return CheckMesh(mesh, true, token, Int32.MaxValue, contacts).Solid;
        }

        static Plate CheckMesh(MeshData mesh, bool forceSolid, CancellationToken token, int limit, HashSet<int> contacts)
        {
            if(mesh==null || mesh.Vertices==null || mesh.Indices==null || mesh.Indices.Length%3!=0 ||
               mesh.Indices.Length<12 || mesh.Indices.Length>limit)
                throw Invalid("Неверная треугольная оболочка проекта.");
            token.ThrowIfCancellationRequested();
            var input=new SolidInput(token, limit, mesh.Indices.Length,
                                     Math.Min(mesh.Vertices.Length, mesh.Indices.Length));
            for(int i=0;i<mesh.Indices.Length;i+=3)
            {
                int a=mesh.Indices[i],b=mesh.Indices[i+1],c=mesh.Indices[i+2];
                if((uint)a>=mesh.Vertices.Length || (uint)b>=mesh.Vertices.Length || (uint)c>=mesh.Vertices.Length)
                    throw Invalid("Неверный индекс вершины оболочки.");
                input.Add(mesh.Vertices[a],mesh.Vertices[b],mesh.Vertices[c]);
            }
            return input.Finish(forceSolid, contacts);
        }

        public static Plate ReadStl(string path) { return ReadStl(path, CancellationToken.None); }

        public static Plate ReadStl(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            SolidInput input;
            using (FileStream file = File.OpenRead(path))
            {
                if (file.Length > MaxInputBytes) throw Invalid("STL превышает ограничение импорта 128 МиБ.");
                using (var reader = new BinaryReader(file, Encoding.ASCII, true))
                {
                    if (file.Length >= 84)
                    {
                        file.Position = 80;
                        uint count = reader.ReadUInt32();
                        if (84L + count*50L == file.Length)
                        {
                            if (count == 0) throw Invalid("В исходном STL нет треугольников.");
                            input = new SolidInput(token, MaxFacets * 3, checked((int)count * 3), (int)count / 2);
                            for (uint i=0; i<count; i++)
                            {
                                reader.ReadSingle(); reader.ReadSingle(); reader.ReadSingle();
                                input.Add(ReadPoint(reader), ReadPoint(reader), ReadPoint(reader));
                                reader.ReadUInt16();
                            }
                            return input.Finish();
                        }
                    }
                }
                file.Position = 0;
                input = new SolidInput(token);
                try
                {
                    using (var text = new StreamReader(file, new UTF8Encoding(false, true), true))
                        ReadAscii(text,input);
                }
                catch (DecoderFallbackException)
                {
                    throw Invalid("STL повреждён: проверьте размер бинарного файла или кодировку ASCII.");
                }
            }
            return input.Finish();
        }

        static V3 ReadPoint(BinaryReader r) { return new V3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
        static string Line(StreamReader r)
        {
            string line;
            while ((line = r.ReadLine()) != null)
            {
                line = line.Trim();
                if (line.Length > 8192) throw Invalid("Неверный формат строки ASCII STL.");
                if (line.Length != 0) return line;
            }
            return null;
        }
        static string[] Words(string s) { return (s ?? "").Split((char[])null, StringSplitOptions.RemoveEmptyEntries); }
        static bool Is(string a,string b) { return String.Equals(a,b,StringComparison.OrdinalIgnoreCase); }
        static bool Named(string line, string key)
        {
            string[] w = Words(line);
            return w.Length > 0 && Is(w[0],key);
        }
        static void ReadAscii(StreamReader reader, SolidInput sink)
        {
            string start = Line(reader);
            do
            {
                if (!Named(start, "solid")) throw Invalid("Каждый объект ASCII STL должен начинаться строкой solid.");
                ReadAsciiSolid(reader, sink);
                start = Line(reader);
            }
            while (start != null);
        }

        static void ReadAsciiSolid(StreamReader reader, SolidInput sink)
        {
            string line;
            while ((line = Line(reader)) != null && !Named(line, "endsolid"))
            {
                string[] facet = Words(line), loop = Words(Line(reader));
                if (facet.Length != 5 || !Is(facet[0],"facet") || !Is(facet[1],"normal") ||
                    loop.Length != 2 || !Is(loop[0],"outer") || !Is(loop[1],"loop"))
                    throw Invalid("Повреждено описание грани ASCII STL.");
                var tri = new V3[3];
                for (int i=0; i<3; i++)
                {
                    string[] vertex = Words(Line(reader));
                    if (vertex.Length != 4 || !Is(vertex[0],"vertex")) throw Invalid("В грани ASCII STL отсутствует вершина.");
                    tri[i] = new V3(Number(vertex[1]),Number(vertex[2]),Number(vertex[3]));
                }
                if (!Is(Line(reader),"endloop") || !Is(Line(reader),"endfacet")) throw Invalid("Повреждено окончание грани ASCII STL.");
                sink.Add(tri[0],tri[1],tri[2]);
            }
            if (line == null) throw Invalid("В ASCII STL отсутствует завершающая строка endsolid.");
        }
        static double Number(string s)
        {
            double n;
            if (!double.TryParse(s,NumberStyles.Float,CultureInfo.InvariantCulture,out n)) throw Invalid("Некорректная координата STL.");
            return n;
        }

        sealed class SolidInput
        {
            readonly CancellationToken token;
            readonly int indexLimit;
            List<V3> points;
            Dictionary<V3,int> ids;
            List<int> growingFaces;
            int[] fixedFaces;
            int indexCount;

            internal SolidInput(CancellationToken token, int indexLimit = MaxFacets * 3, int knownIndices = 0,
                                int estimatedVertices = 0)
            {
                this.token = token;
                this.indexLimit = indexLimit;
                points = new List<V3>(estimatedVertices);
                ids = new Dictionary<V3,int>(estimatedVertices, new PointsEqual());
                if (knownIndices != 0) fixedFaces = new int[knownIndices];
                else growingFaces = new List<int>();
            }
            struct PointsEqual : IEqualityComparer<V3>
            {
                public bool Equals(V3 a,V3 b) { return SameXY(a,b) && a.Z==b.Z; }
                public int GetHashCode(V3 p) { unchecked { return (p.X.GetHashCode()*397 ^ p.Y.GetHashCode())*397 ^ p.Z.GetHashCode(); } }
            }
            int Id(V3 p)
            {
                if (!ValidCoordinate(p.X) || !ValidCoordinate(p.Y) || !ValidCoordinate(p.Z))
                    throw Invalid("Координаты STL должны быть конечными и находиться в пределах ±1000 мм.");
                int index;
                if (!ids.TryGetValue(p,out index)) { index=points.Count; ids.Add(p,index); points.Add(p); }
                return index;
            }
            internal void Add(V3 a,V3 b,V3 c)
            {
                if ((indexCount & 2047) == 0) token.ThrowIfCancellationRequested();
                if (indexCount >= indexLimit)
                    throw Invalid(String.Format(CultureInfo.GetCultureInfo("ru-RU"),"Превышен предел в {0:N0} граней.",indexLimit / 3));
                int i=Id(a), j=Id(b), k=Id(c);
                V3 normal=V3.Cross(V3.Minus(b,a),V3.Minus(c,a));
                if(normal.X==0 && normal.Y==0 && normal.Z==0) throw Invalid("В исходном STL есть грань нулевой площади.");
                if (fixedFaces != null)
                {
                    fixedFaces[indexCount] = i; fixedFaces[indexCount + 1] = j; fixedFaces[indexCount + 2] = k;
                }
                else
                {
                    growingFaces.Add(i); growingFaces.Add(j); growingFaces.Add(k);
                }
                indexCount += 3;
            }
            internal Plate Finish(bool forceSolid=false, HashSet<int> contacts=null)
            {
                token.ThrowIfCancellationRequested();
                if (indexCount == 0) throw Invalid("Нужна замкнутая оболочка без открытых рёбер.");
                var mesh = new MeshData { Vertices = points.ToArray(), Indices = fixedFaces ?? growingFaces.ToArray() };
                // Release the input buffers before the independent BVH and its shell labels are built.
                points = null; ids = null; growingFaces = null; fixedFaces = null;
                var problem = SolidMeshPrecision.CheckEdges(mesh.Indices, mesh.Vertices.Length, token);
                if (problem == SolidMeshPrecision.EdgeProblem.Open)
                    throw Invalid("Нужна замкнутая оболочка без открытых рёбер.");
                if (problem != SolidMeshPrecision.EdgeProblem.None)
                    throw Invalid("STL содержит несогласованные или неманифолдные рёбра.");
                if (!forceSolid && CouldBeFlat(mesh.Vertices))
                {
                    try { return FlatPlate(mesh); }
                    catch (InvalidDataException) { /* Try the general bounded solid. */ }
                }
                return new Plate(new SolidDomain(mesh, token, contacts));
            }

            bool CouldBeFlat(V3[] vertices)
            {
                // The minimum supporting width of any XY outline cannot exceed
                // either dimension of its axis-aligned box.
                V3 low = vertices[0], high = low;
                for (int i = 1; i < vertices.Length; i++)
                {
                    if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                    V3 p = vertices[i];
                    low.X = Math.Min(low.X,p.X); low.Y = Math.Min(low.Y,p.Y); low.Z = Math.Min(low.Z,p.Z);
                    high.X = Math.Max(high.X,p.X); high.Y = Math.Max(high.Y,p.Y); high.Z = Math.Max(high.Z,p.Z);
                }
                return 3*(high.Z-low.Z) <= Math.Min(high.X-low.X, high.Y-low.Y)*(1+1e-7);
            }

            Plate FlatPlate(MeshData mesh)
            {
                var points = mesh.Vertices;
                var faces = mesh.Indices;
                var hull=Hull(points);
                var plate=new Plate(hull, points.Min(p=>p.Z),points.Max(p=>p.Z));
                double eps=plate.RecognitionTolerance;
                double bottomArea=0, topArea=0;
                int orientation=0;
                for(int i=0;i<faces.Length;i+=3)
                {
                    if ((i & 2047) == 0) token.ThrowIfCancellationRequested();
                    V3 a=points[faces[i]],b=points[faces[i+1]],c=points[faces[i+2]];
                    V3 normal=V3.Cross(V3.Minus(b,a),V3.Minus(c,a));
                    double sign;
                    if (OnLevel(a,b,c,plate.ZMin,eps)) { sign=-normal.Z; bottomArea+=Math.Abs(normal.Z)*.5; }
                    else if (OnLevel(a,b,c,plate.ZMax,eps)) { sign=normal.Z; topArea+=Math.Abs(normal.Z)*.5; }
                    else
                    {
                        V3 middle=new V3((a.X+b.X+c.X)/3,(a.Y+b.Y+c.Y)/3,0);
                        int e=FindSide(hull,middle,eps);
                        if(e<0 || !FitsSide(hull,e,a,b,c,eps))
                        {
                            for(e=0;e<hull.Length && !FitsSide(hull,e,a,b,c,eps);e++) { }
                            if(e==hull.Length) throw Invalid("Грань не принадлежит плоской выпуклой пластине.");
                        }
                        V3 u=hull[e],v=hull[(e+1)%hull.Length];
                        sign=normal.X*(v.Y-u.Y)-normal.Y*(v.X-u.X);
                    }
                    if(sign==0 || (orientation!=0 && Math.Sign(sign)!=orientation))
                        throw Invalid("Структура оболочки не соответствует сплошной выпуклой пластине.");
                    orientation=Math.Sign(sign);
                }
                double area=0;
                for(int i=1;i<hull.Length-1;i++) area+=Cross(hull[0],hull[i],hull[i+1])*.5;
                if(Math.Abs(topArea-area)>area*1e-6 || Math.Abs(bottomArea-area)>area*1e-6)
                    throw Invalid("Торцы должны полностью закрывать одну сплошную пластину.");
                // Keep the imported facets for picking. The generation grid still follows the convex outline.
                var indices = faces;
                if (orientation < 0)
                    for (int i=0; i<indices.Length; i+=3)
                    {
                        int swap = indices[i+1]; indices[i+1] = indices[i+2]; indices[i+2] = swap;
                    }
                plate.importedFlatBoundary = mesh;
                return plate;
            }
            static bool FitsSide(V3[] hull,int e,V3 a,V3 b,V3 c,double eps)
            {
                V3 u=hull[e],v=hull[(e+1)%hull.Length];
                double tol=eps*Length(u,v);
                return Math.Abs(Cross(u,v,a))<=tol && Math.Abs(Cross(u,v,b))<=tol && Math.Abs(Cross(u,v,c))<=tol;
            }
            static bool OnLevel(V3 a,V3 b,V3 c,double z,double eps)
            { return Math.Abs(a.Z-z)<=eps && Math.Abs(b.Z-z)<=eps && Math.Abs(c.Z-z)<=eps; }
            static int FindSide(V3[] hull,V3 p,double eps)
            {
                int end=hull.Length-1;
                if(Math.Abs(Cross(hull[0],hull[1],p))<=eps*Length(hull[0],hull[1])) return 0;
                if(Math.Abs(Cross(hull[end],hull[0],p))<=eps*Length(hull[end],hull[0])) return end;
                int lo=1,hi=end;
                while(hi-lo>1)
                {
                    int mid=(lo+hi)/2;
                    if(Cross(hull[0],hull[mid],p)>=0) lo=mid; else hi=mid;
                }
                return Math.Abs(Cross(hull[lo],hull[hi],p))<=eps*Length(hull[lo],hull[hi]) ? lo : -1;
            }
        }

        // A ring grid follows every edge of the polygon. Sampling remains in world coordinates.
        internal sealed class PlanarGrid
        {
            internal readonly List<V3> Points=new List<V3>();
            internal readonly List<int> Triangles=new List<int>();
            internal readonly int BoundaryStart, BoundaryCount;
            internal readonly double ZMin, ZMax;

            // First float32 on the allowed side of an interior cap plane.
            static double InteriorHeight(double value, bool lower)
            {
                float rounded = (float)value;
                if (lower ? rounded >= value : rounded <= value) return rounded;
                if (rounded == 0) return lower ? float.Epsilon : -float.Epsilon;
                int bits = BitConverter.ToInt32(BitConverter.GetBytes(rounded), 0);
                bits += ((rounded > 0) == lower) ? 1 : -1;
                return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
            }

            static double InsetFraction(Plate plate, V3 center)
            {
                // Scaling the convex outline towards its interior point moves each
                // edge inward by that fraction of the point-to-support-line distance.
                double errorX = 1.1920928955078125e-7 * Math.Max(Math.Abs(plate.XMin), Math.Abs(plate.XMax));
                double errorY = 1.1920928955078125e-7 * Math.Max(Math.Abs(plate.YMin), Math.Abs(plate.YMax));
                double fraction = 0;
                V3[] hull = plate.perimeter;
                for (int i = 0; i < hull.Length; i++)
                {
                    V3 a = hull[i], b = hull[(i+1)%hull.Length];
                    double scale = Length(a,b);
                    double required = plate.RecognitionTolerance * scale +
                                      Math.Abs(b.Y-a.Y)*errorX + Math.Abs(b.X-a.X)*errorY;
                    double support = Cross(a,b,center);
                    if (!(support > 0)) { fraction = double.PositiveInfinity; break; }
                    fraction = Math.Max(fraction, required/support);
                }
                if (!(fraction < 1))
                    throw new ArgumentException("Контур слишком узок для точности STL при этих координатах. " +
                                                "Увеличьте ширину пластины или сместите её ближе к нулю.");
                return fraction;
            }
            internal PlanarGrid(Plate plate,double spacing,int layers,int maxCells)
            {
                V3[] hull=plate.perimeter;
                var center=new V3(hull.Average(p=>p.X),hull.Average(p=>p.Y),0);
                double inset = InsetFraction(plate, center);
                ZMin = InteriorHeight(plate.ZMin + plate.RecognitionTolerance, true);
                ZMax = InteriorHeight(plate.ZMax - plate.RecognitionTolerance, false);
                if (!(ZMin < ZMax))
                    throw new ArgumentException("Между торцами пластины недостаточно различных координат float32. " +
                                                "Увеличьте толщину или сместите пластину ближе к нулю.");
                int rings=Math.Max(1,(int)Math.Ceiling(hull.Max(p=>Length(p,center))/spacing));
                var splits=new int[hull.Length];
                int segments=0;
                for(int i=0;i<hull.Length;i++)
                {
                    splits[i]=Math.Max(1,(int)Math.Ceiling(Length(hull[i],hull[(i+1)%hull.Length])/spacing));
                    segments+=splits[i];
                }
                if((long)segments*rings*layers>maxCells)
                    throw new ArgumentException("Сетка импортированной пластины превышает лимит. Снизьте детализацию или увеличьте период.");
                var rim=new List<V3>(segments);
                for(int i=0;i<hull.Length;i++)
                {
                    V3 a=hull[i],b=hull[(i+1)%hull.Length];
                    for(int j=0;j<splits[i];j++)
                    {
                        double t=(double)j/splits[i];
                        double x = a.X+t*(b.X-a.X), y = a.Y+t*(b.Y-a.Y);
                        rim.Add(new V3(x+inset*(center.X-x), y+inset*(center.Y-y), 0));
                    }
                }
                Points.Add(center);
                for(int ring=1;ring<=rings;ring++)
                {
                    int start=Points.Count;
                    double f=(double)ring/rings;
                    foreach(V3 p in rim) Points.Add(ring==rings ? p : new V3(center.X+f*(p.X-center.X),center.Y+f*(p.Y-center.Y),0));
                    for(int i=0;i<segments;i++)
                    {
                        int a=start+i,b=start+(i+1)%segments;
                        if(ring==1) Tri(0,a,b);
                        else { Tri(a-segments,a,b); Tri(a-segments,b,b-segments); }
                    }
                }
                BoundaryCount=segments; BoundaryStart=Points.Count-segments;
            }
            void Tri(int a,int b,int c) { Triangles.Add(a); Triangles.Add(b); Triangles.Add(c); }
        }
    }
}
