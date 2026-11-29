using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TpmsStudio
{
    [DataContract]
    public sealed class ProjectFile
    {
        [DataMember(IsRequired = true)] public int version;
        [DataMember(IsRequired = true)] public string surface;
        [DataMember(IsRequired = true)] public double[] min;
        [DataMember(IsRequired = true)] public double[] max;
        [DataMember(IsRequired = true)] public double periodMm;
        [DataMember(IsRequired = true)] public double nominalWallMm;
        [DataMember(IsRequired = true)] public int samplesPerPeriod;
        [DataMember(EmitDefaultValue = false)] public bool localRefinement;
        [DataMember] public bool planeMode;
        [DataMember(EmitDefaultValue = false)] public string category;
        [DataMember(EmitDefaultValue = false)] public string plateName;
        [DataMember(EmitDefaultValue = false)] public double[] outlineXY;
        [DataMember(EmitDefaultValue = false)] public double? targetPorosityPercent;
        [DataMember(EmitDefaultValue = false)] public bool singleBodyPorosity;
        [DataMember(EmitDefaultValue = false)] public ProjectMesh boundaryMesh;
        [DataMember(EmitDefaultValue = false)] public ProjectGradient gradient;
        [DataMember(EmitDefaultValue = false)] public ProjectMorph morph;
        [DataMember(EmitDefaultValue = false)] public ProjectDepth depth;

        // Includes the binary mesh encoded as JSON strings and a possible per-face selection.
        internal const long MaxFileBytes = 128L * 1024 * 1024;

        public static ProjectFile FromSpec(Spec spec, bool planes)
        {
            return FromSpec(spec, planes, null, null, null);
        }

        public static ProjectFile FromSpec(Spec spec, bool planes, Plate plate, string name, string group)
        {
            return FromSpec(spec, planes, plate, name, group, null);
        }

        public static ProjectFile FromSpec(Spec spec, bool planes, Plate plate, string name, string group, double? targetPercent)
        {
            if (targetPercent.HasValue) Porosity.ValidateTarget(targetPercent.Value);
            var file = new ProjectFile {
                version = spec.LocalRefinement ? 12 : targetPercent.HasValue ? 3 : 2, targetPorosityPercent = targetPercent,
                localRefinement = spec.LocalRefinement,
                surface = spec.Kind.ToString(), planeMode = planes, category = group,
                min = new[] {spec.XMin, spec.YMin, spec.ZMin},
                max = new[] {spec.XMax, spec.YMax, spec.ZMax},
                periodMm = spec.Period, nominalWallMm = spec.Thickness, samplesPerPeriod = spec.Samples
            };
            if (plate != null)
            {
                file.plateName = name;
                if (plate.IsSolid)
                {
                    if (!spec.LocalRefinement) file.version = 4;
                    file.boundaryMesh = ProjectMesh.FromMesh(plate.BoundaryMesh);
                    return file;
                }
                var points = plate.Outline;
                file.outlineXY = new double[points.Length * 2];
                for (int i = 0; i < points.Length; i++)
                {
                    file.outlineXY[2*i] = points[i].X;
                    file.outlineXY[2*i+1] = points[i].Y;
                }
            }
            return file;
        }

        public static ProjectFile FromSingleBody(Spec spec, bool planes, Plate plate, string name, string group, double targetPercent)
        {
            var file = FromSpec(spec, planes, plate, name, group, targetPercent);
            if (plate != null && !file.BoundsMatch(plate))
                throw new ArgumentException("Габариты области должны совпадать с импортированной деталью.");
            file.version = 13;
            file.singleBodyPorosity = true;
            return file;
        }

        public static ProjectFile FromGradient(Spec spec, bool planes, Plate plate, string name, string group, GradedProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            Geometry.Validate(spec);
            profile.Validate(spec);
            var file = FromProfileSpec(spec, planes, plate, name, group);
            // Keep Gyroid projects readable by earlier releases.
            if (!spec.LocalRefinement)
                file.version = spec.Kind == SurfaceKind.Gyroid ? (profile.ZoneCount == 3 ? 5 : 6) : 8;
            file.gradient = ProjectGradient.FromProfile(profile);
            return file;
        }

        public static ProjectFile FromMorph(Spec spec, bool planes, Plate plate, string name, string group, MorphProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            Geometry.Validate(spec);
            profile.Validate(spec);
            var file = FromProfileSpec(spec, planes, plate, name, group);
            bool implicitDiamond = !spec.LocalRefinement && !profile.BridgeBand && !profile.ConnectedOnly && profile.FromKind == SurfaceKind.Gyroid &&
                profile.ToKind == SurfaceKind.Diamond;
            // Older readers must not build a disconnected model from a connected-part project.
            if (!spec.LocalRefinement)
                file.version = profile.BridgeBand ? 11 : profile.ConnectedOnly ? 10 : implicitDiamond ? 6 : 9;
            file.morph = ProjectMorph.FromProfile(profile, implicitDiamond);
            return file;
        }

        public static ProjectFile FromDepth(Spec spec, bool planes, Plate plate, string name, string group, DepthProfile profile)
        {
            if (profile == null) throw new ArgumentNullException("profile");
            Geometry.Validate(spec);
            profile.Validate(spec, plate);
            var file = FromProfileSpec(spec, planes, plate, name, group);
            if (!spec.LocalRefinement) file.version = spec.Kind == SurfaceKind.Gyroid ? 7 : 8;
            // The outline preserves the plate builder. The triangles define precisely what was picked.
            if (file.boundaryMesh == null) file.boundaryMesh = ProjectMesh.FromMesh(plate.BoundaryMesh);
            file.depth = ProjectDepth.FromProfile(profile);
            return file;
        }

        static ProjectFile FromProfileSpec(Spec spec, bool planes, Plate plate, string name, string group)
        {
            var file = FromSpec(spec, planes, plate, name, group);
            if (plate != null && !file.BoundsMatch(plate))
                throw new ArgumentException("Координаты проекта должны совпадать с габаритами импортированной детали.");
            return file;
        }

        bool HasExpectedPayload()
        {
            if (version == 13 || singleBodyPorosity)
                return version == 13 && singleBodyPorosity && targetPorosityPercent.HasValue &&
                    gradient == null && morph == null && depth == null && (boundaryMesh == null || outlineXY == null);
            if (localRefinement != (version == 12)) return false;
            if (version == 12)
            {
                int modes = (morph != null ? 1 : 0) + (gradient != null ? 1 : 0) +
                    (depth != null ? 1 : 0) + (targetPorosityPercent.HasValue ? 1 : 0);
                if (modes > 1) return false;
                return depth != null ? boundaryMesh != null : boundaryMesh == null || outlineXY == null;
            }
            if (version >= 9 && version <= 11)
                return morph != null && gradient == null && depth == null && !targetPorosityPercent.HasValue &&
                    (boundaryMesh == null || outlineXY == null);
            // Versions 5 through 7 defined zoned Gyroid and the directed Gyroid/Diamond pair.
            if (version >= 5 && version <= 7 && surface != SurfaceKind.Gyroid.ToString()) return false;
            if (version == 7 || depth != null)
                return (version == 7 || version == 8) && depth != null && boundaryMesh != null &&
                    gradient == null && morph == null && !targetPorosityPercent.HasValue;
            if (version == 5 || version == 6 || version == 8)
            {
                if (targetPorosityPercent.HasValue || (boundaryMesh != null && outlineXY != null)) return false;
                return gradient != null ? morph == null : version == 6 && morph != null;
            }
            if (gradient != null || morph != null) return false;
            if (version == 4)
                return boundaryMesh != null && outlineXY == null;
            return version >= 1 && version <= 3 && boundaryMesh == null && (version == 3) == targetPorosityPercent.HasValue;
        }

        public Spec ToSpec()
        {
            GradedProfile profile;
            MorphProfile morphProfile;
            return ReadSpec(out profile, out morphProfile);
        }

        public GradedProfile RestoreGradient()
        {
            GradedProfile profile;
            MorphProfile morphProfile;
            ReadSpec(out profile, out morphProfile);
            return profile;
        }

        public MorphProfile RestoreMorph()
        {
            GradedProfile gradeProfile;
            MorphProfile morphProfile;
            ReadSpec(out gradeProfile, out morphProfile);
            return morphProfile;
        }

        Spec ReadSpec(out GradedProfile profile, out MorphProfile morphProfile)
        {
            SurfaceKind kind;
            if (!HasExpectedPayload() ||
                !Enum.TryParse(surface, false, out kind) || kind.ToString() != surface ||
                !Enum.IsDefined(typeof(SurfaceKind), kind) || min == null || max == null ||
                min.Length != 3 || max.Length != 3 ||
                (samplesPerPeriod != 12 && samplesPerPeriod != 16 && samplesPerPeriod != 24))
                throw new InvalidDataException("Неподдерживаемый формат проекта или детализация сетки.");
            if (targetPorosityPercent.HasValue) Porosity.ValidateTarget(targetPorosityPercent.Value);
            Spec spec = new Spec {
                Kind = kind, XMin = min[0], YMin = min[1], ZMin = min[2],
                XMax = max[0], YMax = max[1], ZMax = max[2],
                Period = periodMm, Thickness = nominalWallMm, Samples = samplesPerPeriod, LocalRefinement = localRefinement
            };
            Geometry.Validate(spec);
            if (boundaryMesh != null) boundaryMesh.ValidateStorage();
            if (depth != null) depth.Definition().ValidateDefinition(spec, boundaryMesh.triangleCount);
            profile = gradient == null ? null : gradient.ToProfile(spec, version);
            morphProfile = morph == null ? null : morph.ToProfile(spec, version);
            return spec;
        }

        internal static GradingAxis ReadAxis(string text)
        {
            GradingAxis axis;
            if (!Enum.TryParse(text, false, out axis) || !Enum.IsDefined(typeof(GradingAxis), axis) || text != axis.ToString())
                throw new InvalidDataException("В проекте должна быть указана ось X, Y или Z.");
            return axis;
        }

        public DepthProfile RestoreDepth()
        {
            return depth == null ? null : RestoreDepth(RestorePlate());
        }

        public DepthProfile RestoreDepth(Plate restoredPlate)
        {
            if (depth == null) return null;
            var spec = ToSpec();
            if (restoredPlate == null || !BoundsMatch(restoredPlate) || restoredPlate.IsSolid != (outlineXY == null))
                throw new InvalidDataException("Исходная форма не соответствует поверхности зон по глубине.");
            var profile = depth.Restore(boundaryMesh.ToMesh(), restoredPlate.BoundaryMesh);
            profile.Validate(spec, restoredPlate);
            return profile;
        }

        public Plate RestorePlate()
        {
            if (!HasExpectedPayload()) throw new InvalidDataException("Некорректная область построения в проекте.");
            if (boundaryMesh != null && outlineXY == null)
            {
                Plate solid = Plate.FromMesh(boundaryMesh.ToMesh());
                if (!BoundsMatch(solid))
                    throw new InvalidDataException("Габариты проекта и сохранённой STL-детали расходятся.");
                return solid;
            }
            if (outlineXY == null) return null;
            if (version == 1 || outlineXY.Length < 6 || outlineXY.Length > 4096 || outlineXY.Length % 2 != 0)
                throw new InvalidDataException("Некорректный контур пластины в проекте.");
            var points = new V3[outlineXY.Length / 2];
            for (int i=0; i<points.Length; i++) points[i] = new V3(outlineXY[2*i], outlineXY[2*i+1], min[2]);
            var plate = Plate.FromOutline(points, min[2], max[2]);
            if (!BoundsMatch(plate))
                throw new InvalidDataException("Габариты проекта и сохранённый контур расходятся.");
            if (depth != null)
            {
                if (boundaryMesh == null) throw new InvalidDataException("В проекте отсутствует исходная поверхность пластины.");
                var source = Plate.FromBoundaryMesh(boundaryMesh.ToMesh());
                if (source.IsSolid || !BoundsMatch(source) || !SameOutline(plate.Outline, source.Outline))
                    throw new InvalidDataException("Треугольники исходной поверхности не соответствуют сохранённому контуру пластины.");
                return source;
            }
            return plate;
        }

        static bool SameOutline(V3[] a, V3[] b)
        {
            // Both contours come from Plate's canonical convex hull.
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i].X != b[i].X || a[i].Y != b[i].Y) return false;
            return true;
        }

        bool BoundsMatch(Plate plate)
        {
            return plate.XMin == min[0] && plate.YMin == min[1] && plate.ZMin == min[2] &&
                plate.XMax == max[0] && plate.YMax == max[1] && plate.ZMax == max[2];
        }

        internal string RestoreCategory(SurfaceKind kind)
        {
            string group = Catalog.NormalizeGroup(category);
            if (group == null || Array.IndexOf(Catalog.ForGroup(group), kind) < 0) return Catalog.All;
            return group;
        }

        public static ProjectFile Read(string path)
        {
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length > MaxFileBytes) throw new InvalidDataException("Размер файла проекта превышает 128 МиБ.");
                var serializer = new DataContractJsonSerializer(typeof(ProjectFile));
                var data = (ProjectFile)serializer.ReadObject(input);
                if (data == null) throw new InvalidDataException("Пустой проект.");
                data.ToSpec();
                return data;
            }
        }

        // Confirmation may save the document to the very path being opened.
        internal static Task<ProjectFile> ReadAfterConfirmationAsync(string path, Func<bool> confirm)
        {
            if (!confirm()) return Task.FromResult<ProjectFile>(null);
            return Task.Run(() => Read(path));
        }

        public void Save(string path)
        {
            ToSpec();
            string target = Path.GetFullPath(path);
            string temp = Path.Combine(Path.GetDirectoryName(target), "." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(ProjectFile)).WriteObject(output, this);
                    if (output.Length > MaxFileBytes) throw new InvalidDataException("Размер файла проекта превышает 128 МиБ.");
                    output.Flush(true);
                }
                if (File.Exists(target)) ReplaceExisting(temp, target, File.Replace);
                else File.Move(temp, target);
            }
            finally { DeleteTemporaryFile(temp); }
        }

        internal static void ReplaceExisting(string staged, string target, Action<string, string, string> replace)
        {
            string backup = staged + ".bak";
            for (int delayMs = 20; ; delayMs *= 2)
            {
                try { replace(staged, target, backup); }
                catch (IOException e)
                {
                    // On 1177 Windows has renamed the original to backup. Move never overwrites a concurrent save.
                    if (e.HResult == unchecked((int)0x80070499))
                    {
                        try { File.Move(backup, target); }
                        catch (Exception restoreError)
                        {
                            throw new IOException("Не удалось восстановить прежнее имя проекта. Копия исходного файла: " +
                                backup, restoreError);
                        }
                        throw;
                    }
                    // Sharing/lock violations and ERROR_UNABLE_TO_REMOVE_REPLACED leave both names intact.
                    const int sharingViolation = unchecked((int)0x80070020);
                    const int lockViolation = unchecked((int)0x80070021);
                    const int unableToRemoveReplaced = unchecked((int)0x80070497);
                    if (delayMs > 160 || (e.HResult != sharingViolation && e.HResult != lockViolation &&
                        e.HResult != unableToRemoveReplaced)) throw;
                    Thread.Sleep(delayMs);
                    continue;
                }
                DeleteTemporaryFile(backup);
                return;
            }
        }

        static void DeleteTemporaryFile(string path)
        {
            // A scanner may briefly hold a staging or backup file. Its cleanup cannot change the commit's outcome.
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [DataContract]
    public sealed class ProjectGradient
    {
        [DataMember(IsRequired = true)] public string axis;
        [DataMember(IsRequired = true)] public double[] targetsPercent;
        [DataMember(IsRequired = true)] public double[] transitionCentersMm;
        [DataMember(IsRequired = true)] public double[] transitionWidthsMm;

        internal static ProjectGradient FromProfile(GradedProfile profile)
        {
            return new ProjectGradient {
                axis = profile.Axis.ToString(),
                targetsPercent = profile.Targets,
                transitionCentersMm = profile.Centers,
                transitionWidthsMm = profile.Widths
            };
        }

        internal GradedProfile ToProfile(Spec spec, int version)
        {
            if (version == 5 && (targetsPercent == null || targetsPercent.Length != 3))
                throw new InvalidDataException("Градиент проекта версии 5 должен содержать три целевые пористости.");
            var profile = GradedProfile.FromZones(ProjectFile.ReadAxis(axis), targetsPercent, transitionCentersMm, transitionWidthsMm);
            profile.Validate(spec);
            return profile;
        }
    }

    [DataContract]
    public sealed class ProjectMorph
    {
        // The project surface is the starting family. Schema 6 implied Diamond at the other end.
        [DataMember(EmitDefaultValue = false)] public string toSurface;
        [DataMember(EmitDefaultValue = false)] public bool connectedOnly;
        [DataMember(EmitDefaultValue = false)] public bool bridgeBand;
        [DataMember(IsRequired = true)] public string axis;
        [DataMember(IsRequired = true)] public double centerMm;
        [DataMember(IsRequired = true)] public double widthMm;
        [DataMember(IsRequired = true)] public double targetPercent;

        internal static ProjectMorph FromProfile(MorphProfile profile, bool implicitDiamond)
        {
            return new ProjectMorph { axis = profile.Axis.ToString(), centerMm = profile.Center,
                widthMm = profile.Width, targetPercent = profile.TargetPercent,
                toSurface = implicitDiamond ? null : profile.ToKind.ToString(), connectedOnly = profile.ConnectedOnly || profile.BridgeBand,
                bridgeBand = profile.BridgeBand };
        }

        internal MorphProfile ToProfile(Spec spec, int version)
        {
            var end = SurfaceKind.Diamond;
            if ((bridgeBand && (!connectedOnly || (version != 11 && version != 12))) || (version == 11 && !bridgeBand))
                throw new InvalidDataException("Формат 11 предназначен для связной детали с перемычками в полосе.");
            if (connectedOnly && version < 10)
                throw new InvalidDataException("Параметр «Одна связная деталь» требует формат проекта версии 10.");
            if (version >= 9 && version <= 12)
            {
                if (!Enum.TryParse(toSurface, false, out end) || !Enum.IsDefined(typeof(SurfaceKind), end) ||
                    end.ToString() != toSurface)
                    throw new InvalidDataException("В проекте перехода не указано допустимое конечное семейство.");
            }
            else if (toSurface != null)
                throw new InvalidDataException("В проекте версии 6 конечное семейство перехода — Diamond.");
            var profile = new MorphProfile { FromKind = spec.Kind, ToKind = end, Axis = ProjectFile.ReadAxis(axis), Center = centerMm,
                Width = widthMm, TargetPercent = targetPercent, ConnectedOnly = connectedOnly, BridgeBand = bridgeBand };
            profile.Validate(spec);
            return profile;
        }
    }

    [DataContract]
    public sealed class ProjectDepth
    {
        [DataMember(IsRequired = true)] public int[] faceIndices;
        [DataMember(IsRequired = true)] public double[] targetsPercent;
        [DataMember(IsRequired = true)] public double[] transitionCentersMm;
        [DataMember(IsRequired = true)] public double[] transitionWidthsMm;

        internal static ProjectDepth FromProfile(DepthProfile profile)
        {
            return new ProjectDepth { faceIndices = (int[])profile.FaceIndices.Clone(),
                targetsPercent = (double[])profile.Targets.Clone(), transitionCentersMm = (double[])profile.Centers.Clone(),
                transitionWidthsMm = (double[])profile.Widths.Clone() };
        }

        // Validation can borrow the arrays. A restored editor profile owns its arrays.
        internal DepthProfile Definition()
        {
            return new DepthProfile { FaceIndices = faceIndices, Targets = targetsPercent,
                Centers = transitionCentersMm, Widths = transitionWidthsMm };
        }

        internal DepthProfile Restore(MeshData stored, MeshData restored)
        {
            return new DepthProfile { FaceIndices = MatchSelection(stored, restored),
                Targets = (double[])targetsPercent.Clone(), Centers = (double[])transitionCentersMm.Clone(),
                Widths = (double[])transitionWidthsMm.Clone() };
        }

        int[] MatchSelection(MeshData stored, MeshData restored)
        {
            const string mismatch = "Треугольники сохранённой поверхности не совпадают с границей исходной формы.";
            if (stored.Indices.Length != restored.Indices.Length) throw new InvalidDataException(mismatch);
            int count = stored.Indices.Length / 3;
            int i = 0;
            while (i < count && new FaceKey(stored,i).Equals(new FaceKey(restored,i))) i++;
            if (i == count) return (int[])faceIndices.Clone();

            // Also accept restored surfaces with different face, vertex or winding order.
            var lookup = new Dictionary<FaceKey,int>(count);
            for (i = 0; i < count; i++) lookup.Add(new FaceKey(restored,i),i);
            var remap = new int[count];
            for (i = 0; i < count; i++)
            {
                var key = new FaceKey(stored,i);
                if (!lookup.TryGetValue(key, out remap[i])) throw new InvalidDataException(mismatch);
                lookup.Remove(key);
            }
            return Array.ConvertAll(faceIndices, face => remap[face]);
        }

        struct FaceKey : IEquatable<FaceKey>
        {
            readonly V3 a, b, c;
            internal FaceKey(MeshData mesh, int face)
            {
                int at = 3 * face;
                V3 first = mesh.Vertices[mesh.Indices[at]], middle = mesh.Vertices[mesh.Indices[at+1]],
                    last = mesh.Vertices[mesh.Indices[at+2]];
                Sort(ref first,ref middle); Sort(ref middle,ref last); Sort(ref first,ref middle);
                a = first; b = middle; c = last;
            }
            static void Sort(ref V3 p, ref V3 q)
            {
                if (p.X < q.X || (p.X == q.X && (p.Y < q.Y || (p.Y == q.Y && p.Z <= q.Z)))) return;
                V3 swap = p; p = q; q = swap;
            }
            static bool Same(V3 p, V3 q) { return p.X == q.X && p.Y == q.Y && p.Z == q.Z; }
            public bool Equals(FaceKey other) { return Same(a,other.a) && Same(b,other.b) && Same(c,other.c); }
            public override bool Equals(object other) { return other is FaceKey && Equals((FaceKey)other); }
            static int Hash(int hash, V3 p)
            {
                unchecked { return ((hash*31 + p.X.GetHashCode())*31 + p.Y.GetHashCode())*31 + p.Z.GetHashCode(); }
            }
            public override int GetHashCode() { return Hash(Hash(Hash(17,a),b),c); }
        }
    }

    // Embedded input, independent of the generated TPMS or the original STL path.
    [DataContract]
    public sealed class ProjectMesh
    {
        [DataMember(IsRequired = true)] public int vertexCount;
        [DataMember(IsRequired = true)] public int triangleCount;
        [DataMember(IsRequired = true)] public string verticesFloat64LE;
        [DataMember(IsRequired = true)] public string indicesInt32LE;

        internal static ProjectMesh FromMesh(MeshData mesh)
        {
            var result = new ProjectMesh { vertexCount = mesh.Vertices.Length, triangleCount = mesh.Indices.Length / 3 };
            result.ValidateCounts();
            using (var stream = new MemoryStream(result.vertexCount * 24))
            using (var writer = new BinaryWriter(stream))
            {
                foreach (var vertex in mesh.Vertices)
                {
                    writer.Write(vertex.X); writer.Write(vertex.Y); writer.Write(vertex.Z);
                }
                result.verticesFloat64LE = Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
            }
            using (var stream = new MemoryStream(result.triangleCount * 12))
            using (var writer = new BinaryWriter(stream))
            {
                foreach (int index in mesh.Indices) writer.Write(index);
                result.indicesInt32LE = Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
            }
            return result;
        }

        internal void ValidateCounts()
        {
            if (triangleCount < 4 || triangleCount > Plate.MaxFacets ||
                vertexCount < 4 || vertexCount > 3 * triangleCount)
                throw new InvalidDataException("Недопустимое число вершин или граней сохранённой STL-детали. Допускается до " +
                    Plate.MaxFacets.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " граней.");
        }

        internal void ValidateStorage()
        {
            ValidateCounts();
            RequireBase64Length(verticesFloat64LE, vertexCount * 24);
            RequireBase64Length(indicesInt32LE, triangleCount * 12);
        }

        static void RequireBase64Length(string data, int expected)
        {
            if (data == null || data.Length != 4 * ((expected + 2) / 3))
                throw new InvalidDataException("Размер данных сохранённой STL-детали не совпадает с описанием.");
        }

        static byte[] Decode(string data, int expected)
        {
            byte[] decoded;
            try { decoded = Convert.FromBase64String(data); }
            catch (FormatException e) { throw new InvalidDataException("Повреждена кодировка сохранённой STL-детали.", e); }
            if (decoded.Length != expected) throw new InvalidDataException("Сохранённая STL-деталь повреждена.");
            return decoded;
        }

        internal MeshData ToMesh()
        {
            ValidateStorage();
            var vertices = new V3[vertexCount];
            using (var reader = new BinaryReader(new MemoryStream(Decode(verticesFloat64LE, vertexCount * 24), false)))
                for (int i = 0; i < vertices.Length; i++)
                    vertices[i] = new V3(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble());
            var indices = new int[triangleCount * 3];
            using (var reader = new BinaryReader(new MemoryStream(Decode(indicesInt32LE, triangleCount * 12), false)))
                for (int i = 0; i < indices.Length; i++)
                {
                    int index = reader.ReadInt32();
                    if (index < 0 || index >= vertexCount)
                        throw new InvalidDataException("Неверный индекс вершины сохранённой STL-детали.");
                    indices[i] = index;
                }
            return new MeshData { Vertices = vertices, Indices = indices };
        }
    }
}
