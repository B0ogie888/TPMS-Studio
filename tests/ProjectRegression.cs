using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;
using TpmsStudio;

internal static class ProjectRegression
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    static Spec MakeSpec(double extent)
    {
        return new Spec { Kind = SurfaceKind.Gyroid, XMax = extent, YMax = extent, ZMax = extent,
            Period = 8, Thickness = 1, Samples = 16 };
    }

    static void MustReject(Action load, string description)
    {
        try { load(); }
        catch (InvalidDataException) { return; }
        catch (ArgumentException) { return; }
        catch (SerializationException) { return; }
        throw new InvalidDataException("Accepted invalid project: " + description);
    }

    static GradedProfile MakeGradient(GradingAxis axis, double low, double span)
    {
        return new GradedProfile {
            Axis = axis,
            Center1 = low + span * 0.25, Center2 = low + span * 0.75,
            Width1 = span * 0.125, Width2 = span * 0.1875,
            Target1 = 75.25, Target2 = 66.5, Target3 = 82.125
        };
    }

    static void CheckProfile(GradedProfile expected, ProjectFile saved)
    {
        GradedProfile actual = saved.RestoreGradient();
        Require((saved.version == 5 || saved.version == 6 || saved.version == 8) && !saved.targetPorosityPercent.HasValue &&
            saved.RestoreMorph() == null && actual != null,
            "Graded mode was replaced by a uniform control mode.");
        Require(actual.Axis == expected.Axis && actual.ZoneCount == expected.ZoneCount &&
            actual.Targets.SequenceEqual(expected.Targets) && actual.Centers.SequenceEqual(expected.Centers) &&
            actual.Widths.SequenceEqual(expected.Widths),
            "Axis, targets, world coordinates or full transition widths changed.");
    }

    static void CheckBoundary(Plate original, Plate restored)
    {
        Require(restored != null && restored.IsSolid && restored.VolumeMm3 == original.VolumeMm3,
            "Imported volume changed in the project.");
        MeshData a = original.BoundaryMesh, b = restored.BoundaryMesh;
        Require(a.Indices.Length == b.Indices.Length, "Imported face count changed.");
        for (int i = 0; i < a.Indices.Length; i++)
        {
            V3 p = a.Vertices[a.Indices[i]], q = b.Vertices[b.Indices[i]];
            Require(p.X == q.X && p.Y == q.Y && p.Z == q.Z, "Embedded boundary differs at corner " + i);
        }
    }

    static void CheckGradientProjects(string path, MeshData tetra)
    {
        // A hand-authored v5 fixture pins the public JSON names, units and ordering without using FromGradient.
        File.WriteAllText(path, "{\"version\":5,\"surface\":\"Gyroid\",\"min\":[-4,-6,-8],\"max\":[4,6,8]," +
            "\"periodMm\":6,\"nominalWallMm\":1,\"samplesPerPeriod\":12,\"gradient\":{\"axis\":\"Z\"," +
            "\"targetsPercent\":[55.5,60.25,75],\"transitionCentersMm\":[-3.25,4]," +
            "\"transitionWidthsMm\":[2,1.5]}}");
        var externalProfile = new GradedProfile {Axis=GradingAxis.Z, Target1=55.5, Target2=60.25, Target3=75,
            Center1=-3.25, Center2=4, Width1=2, Width2=1.5};
        CheckProfile(externalProfile,ProjectFile.Read(path));

        var box = MakeSpec(24);
        box.XMin = -24; box.XMax = 0;
        box.YMin = 10; box.YMax = 34;
        box.ZMin = -8; box.ZMax = 16;
        foreach (GradingAxis axis in Enum.GetValues(typeof(GradingAxis)))
        {
            double low = axis == GradingAxis.X ? box.XMin : axis == GradingAxis.Y ? box.YMin : box.ZMin;
            var profile = MakeGradient(axis,low,24);
            if (axis == GradingAxis.Y) profile.Target1 = profile.Target2 = profile.Target3 = 70;
            ProjectFile.FromGradient(box,true,null,null,Catalog.All,profile).Save(path);
            var saved = ProjectFile.Read(path);
            CheckProfile(profile,saved);
            Require(saved.version == 5 && saved.RestorePlate() == null && saved.planeMode && saved.ToSpec().XMin == -24 &&
                saved.ToSpec().Period == box.Period, "Graded box dimensions or placement changed.");
        }

        var spec = MakeSpec(8);
        var grading = MakeGradient(GradingAxis.Z,0,8);
        string source = path + ".source.stl";
        try
        {
            Geometry.WriteStl(tetra,source);
            Plate imported = Plate.ReadStl(source);
            var data = ProjectFile.FromGradient(spec,false,imported,"тетраэдр.stl",Catalog.All,grading);
            data.Save(path);
            File.Delete(source);
            var saved = ProjectFile.Read(path);
            CheckProfile(grading,saved);
            CheckBoundary(imported,saved.RestorePlate());
            Require(saved.plateName == "тетраэдр.stl" && saved.outlineXY == null && saved.boundaryMesh != null,
                "Graded STL project did not embed its three-dimensional input.");
        }
        finally { if (File.Exists(source)) File.Delete(source); }

        var plate = Plate.FromOutline(new[]{new V3(0,0,0),new V3(8,0,0),new V3(6,4,0),new V3(0,4,0)},0,1);
        var plateSpec = MakeSpec(8);
        plateSpec.YMax=4; plateSpec.ZMax=1;
        var plateProfile = MakeGradient(GradingAxis.X,0,8);
        ProjectFile.FromGradient(plateSpec,false,plate,"пластина.stl",Catalog.All,plateProfile).Save(path);
        var contour = ProjectFile.Read(path);
        CheckProfile(plateProfile,contour);
        Require(contour.boundaryMesh == null && contour.RestorePlate().VolumeMm3 == plate.VolumeMm3,
            "Graded convex plate lost its outline.");

        // Exercise reading malformed external projects separately from Save's guard.
        var changes = new Action<ProjectFile>[] {
            f => f.gradient = null,
            f => f.version = 3,
            f => f.targetPorosityPercent = 70,
            f => f.surface = "Diamond",
            f => { f.outlineXY = new double[6]; f.boundaryMesh = new ProjectMesh(); },
            f => f.gradient.axis = "1",
            f => f.gradient.targetsPercent = new double[2],
            f => f.gradient.targetsPercent[1] = 100,
            f => f.gradient.transitionWidthsMm = null,
            f => f.gradient.transitionWidthsMm[0] = 0,
            f => f.gradient.transitionCentersMm[0] = -1,
            f => f.gradient.transitionCentersMm[1] = f.gradient.transitionCentersMm[0]
        };
        foreach (var change in changes)
        {
            var invalid = ProjectFile.FromGradient(spec,false,null,null,null,grading);
            change(invalid);
            using (var stream = File.Create(path))
                new DataContractJsonSerializer(typeof(ProjectFile)).WriteObject(stream,invalid);
            MustReject(() => ProjectFile.Read(path),"invalid gradient schema or transition");
        }

        var preserved = ProjectFile.FromGradient(spec,false,null,null,null,grading);
        preserved.Save(path);
        preserved.gradient.targetsPercent[0] = -1;
        MustReject(() => preserved.Save(path),"invalid overwrite");
        CheckProfile(grading,ProjectFile.Read(path));
    }

    static void CheckVariableZonesAndMorph(string path, Plate solid)
    {
        var spec = MakeSpec(8);
        double[] targets = { 50, 73, 59, 80 }, centers = { 2.25, 4, 6.75 }, widths = { 1, .75, 1.5 };
        for (int count = 2; count <= 4; count++)
        {
            var profile = GradedProfile.FromZones(GradingAxis.Y, targets.Take(count).ToArray(),
                centers.Take(count-1).ToArray(), widths.Take(count-1).ToArray());
            foreach (Plate shape in new[] { null, solid })
            {
                var data = ProjectFile.FromGradient(spec,false,shape,"вход.stl",Catalog.All,profile);
                data.Save(path);
                var saved = ProjectFile.Read(path);
                Require(saved.version == (count == 3 ? 5 : 6), "Wrong project version for zone count " + count);
                CheckProfile(profile,saved);
                if (shape == null) Require(saved.RestorePlate() == null, "Graded box gained an input mesh.");
                else CheckBoundary(shape,saved.RestorePlate());
                if (count == 3)
                {
                    saved.version = 6;
                    saved.Save(path);
                    CheckProfile(profile, ProjectFile.Read(path));
                }
                else
                {
                    saved.version = 5;
                    MustReject(() => saved.Save(path), "variable zones in a version 5 project");
                }
            }
        }

        File.WriteAllText(path, "{\"version\":6,\"surface\":\"Gyroid\",\"min\":[-8,-8,-8],\"max\":[8,8,8]," +
            "\"periodMm\":6,\"nominalWallMm\":1,\"samplesPerPeriod\":16,\"morph\":{\"axis\":\"Z\"," +
            "\"centerMm\":-1.25,\"widthMm\":5,\"targetPercent\":67.125}}");
        var external = ProjectFile.Read(path);
        var externalMorph = external.RestoreMorph();
        Require(external.RestoreGradient() == null && external.ToSpec().Kind == SurfaceKind.Gyroid &&
            externalMorph.FromKind == SurfaceKind.Gyroid && externalMorph.ToKind == SurfaceKind.Diamond &&
            externalMorph.Axis == GradingAxis.Z && externalMorph.Center == -1.25 &&
            externalMorph.Width == 5 && externalMorph.TargetPercent == 67.125,
            "External v6 morph fixture lost its mode, world coordinates or porosity.");

        var morph = new MorphProfile { Axis = GradingAxis.X, Center = 4, Width = 3, TargetPercent = 70.5 };
        foreach (Plate shape in new[] { null, solid })
        {
            ProjectFile.FromMorph(spec,true,shape,"исходная.stl",Catalog.All,morph).Save(path);
            var saved = ProjectFile.Read(path);
            var restored = saved.RestoreMorph();
            Require(saved.version == 6 && saved.RestoreGradient() == null && !saved.targetPorosityPercent.HasValue &&
                restored.Axis == morph.Axis && restored.Center == morph.Center && restored.Width == morph.Width &&
                restored.TargetPercent == morph.TargetPercent, "Morph draft changed after saving.");
            if (shape == null) Require(saved.RestorePlate() == null, "Morph box gained an input mesh.");
            else CheckBoundary(shape,saved.RestorePlate());
        }

        var prism = Plate.FromOutline(new[] {new V3(0,0,0),new V3(8,0,0),new V3(4,8,0),new V3(0,8,0)},0,1);
        var plateSpec = MakeSpec(8);
        plateSpec.ZMax = 1;
        var twoZones = GradedProfile.FromZones(GradingAxis.X, new double[] {60,70}, new double[] {4}, new double[] {2});
        foreach (var project in new[] {
            ProjectFile.FromGradient(plateSpec,false,prism,"пластина.stl",Catalog.All,twoZones),
            ProjectFile.FromMorph(plateSpec,false,prism,"пластина.stl",Catalog.All,morph) })
        {
            project.Save(path);
            var saved = ProjectFile.Read(path);
            var restored = saved.RestorePlate();
            Require(saved.version == 6 && saved.boundaryMesh == null && restored.Outline.Length == 4 &&
                restored.VolumeMm3 == prism.VolumeMm3, "Version 6 convex outline changed.");
        }

        var changes = new Action<ProjectFile>[] {
            f => f.version = 5, f => f.version = 7, f => f.version = 8, f => f.version = 9,
            f => f.morph = null, f => f.surface = "Diamond", f => f.morph.toSurface = "Neovius",
            f => f.targetPorosityPercent = 70, f => f.gradient = new ProjectGradient(),
            f => f.morph.axis = "1", f => f.morph.widthMm = 0, f => f.morph.centerMm = -10,
            f => f.morph.targetPercent = 100
        };
        foreach (var change in changes)
        {
            var invalid = ProjectFile.FromMorph(spec,false,null,null,null,morph);
            change(invalid);
            using (var stream = File.Create(path))
                new DataContractJsonSerializer(typeof(ProjectFile)).WriteObject(stream, invalid);
            MustReject(() => ProjectFile.Read(path), "invalid external morph payload");
        }
        var four = GradedProfile.FromZones(GradingAxis.X,targets,centers,widths);
        var malformed = new Action<ProjectFile>[] {
            f => f.gradient.targetsPercent = new double[] {60},
            f => f.gradient.targetsPercent = new double[] {50,60,70,80,90},
            f => f.gradient.transitionCentersMm = new double[] {2,4},
            f => f.gradient.transitionWidthsMm = new double[] {1,1},
            f => f.gradient.transitionCentersMm[2] = 3,
            f => f.gradient.targetsPercent[3] = 0
        };
        foreach (var change in malformed)
        {
            var invalid = ProjectFile.FromGradient(spec,false,null,null,null,four);
            change(invalid);
            MustReject(() => invalid.Save(path), "invalid v6 zone count, fourth target or third transition");
        }
    }

    // A cavity and a separate component, with different starting corners and winding on input.
    static MeshData Shells(MeshData tetra)
    {
        var points = new V3[12];
        var faces = new int[36];
        double[] scales = { 1, .125, .375 };
        var offsets = new[] { new V3(0,0,0), new V3(1,1,1), new V3(12,0,0) };
        for (int k = 0; k < 3; k++)
        {
            for (int i = 0; i < 4; i++)
            {
                V3 p = tetra.Vertices[i], o = offsets[k];
                points[4*k+i] = new V3(o.X+p.X*scales[k],o.Y+p.Y*scales[k],o.Z+p.Z*scales[k]);
            }
            for (int f = 0; f < 4; f++)
                for (int j = 0; j < 3; j++)
                    faces[12*k+3*f+j] = 4*k + tetra.Indices[3*(3-f) + (k+(k == 1 ? j : 3-j)) % 3];
        }
        return new MeshData { Vertices = points, Indices = faces };
    }

    static bool SameFace(MeshData a, int faceA, MeshData b, int faceB)
    {
        var left = a.Indices.Skip(3*faceA).Take(3).Select(index => a.Vertices[index]);
        var right = b.Indices.Skip(3*faceB).Take(3).Select(index => b.Vertices[index]);
        return left.All(p => right.Any(q => p.X == q.X && p.Y == q.Y && p.Z == q.Z));
    }

    static MeshData SubdivideCapAndSide(MeshData flat)
    {
        var points = new List<V3>(flat.Vertices);
        var faces = new List<int>();
        bool capDone = false, sideDone = false;
        for (int i = 0; i < flat.Indices.Length; i += 3)
        {
            int a = flat.Indices[i], b = flat.Indices[i+1], c = flat.Indices[i+2];
            V3 p = points[a], q = points[b], r = points[c];
            bool cap = !capDone && p.Z == 1 && q.Z == 1 && r.Z == 1;
            bool side = !sideDone && p.Y == 0 && q.Y == 0 && r.Y == 0;
            if (!cap && !side) { faces.AddRange(new[] {a,b,c}); continue; }
            capDone |= cap; sideDone |= side;
            int middle = points.Count;
            points.Add(new V3((float)((p.X+q.X+r.X)/3), (float)((p.Y+q.Y+r.Y)/3), (float)((p.Z+q.Z+r.Z)/3)));
            faces.AddRange(new[] {a,b,middle, b,c,middle, c,a,middle});
        }
        Require(capDone && sideDone, "Missing side or cap to subdivide.");
        return new MeshData { Vertices = points.ToArray(), Indices = faces.ToArray() };
    }

    static void CheckDepthProjects(string path, MeshData tetra)
    {
        var flat = Plate.FromOutline(new[] {new V3(0,0,0),new V3(0,8,0),new V3(4,8,0),new V3(8,0,0)},0,1);
        string stl = path + ".input.stl";
        var subdivided = SubdivideCapAndSide(flat.BoundaryMesh);
        foreach (var input in new[] { flat.BoundaryMesh, subdivided, Shells(tetra) })
        {
            Plate shape;
            try { Geometry.WriteStl(input,stl); shape = Plate.ReadStl(stl); }
            finally { if (File.Exists(stl)) File.Delete(stl); }
            var spec = MakeSpec(8);
            spec.XMax = shape.XMax; spec.YMax = shape.YMax; spec.ZMax = shape.ZMax;
            var mesh = shape.BoundaryMesh;
            int[] picked = { 1, 6, 10 };
            if (input == subdivided)
            {
                Require(!shape.IsSolid && shape.FaceCount == input.Indices.Length/3, "Flat importer discarded the subdivided cap or side.");
                // Last two vertices are the new centres. Select one actual subtriangle of each.
                for (int i = 0; i < 2; i++)
                    picked[i] = Enumerable.Range(0,shape.FaceCount).First(f =>
                        input.Indices.Skip(3*f).Take(3).Contains(input.Vertices.Length-2+i));
                picked[2] = shape.FaceCount-1;
                for (int i = 0; i < picked.Length; i++)
                    Require(SameFace(input,picked[i],mesh,picked[i]),"STL import changed a selected source subtriangle.");
            }
            var profile = new DepthProfile { FaceIndices = (int[])picked.Clone(),
                Targets = new double[] {73.5,58.25,80}, Centers = new double[] {.2,.65}, Widths = new double[] {.075,.125} };
            var data = ProjectFile.FromDepth(spec,false,shape,"поверхность.stl",Catalog.Biomaterials,profile);
            profile.FaceIndices[0] = 0;
            profile.Targets[0] = 1;
            data.Save(path);
            var saved = ProjectFile.Read(path);
            var restoredPlate = saved.RestorePlate();
            var restored = saved.RestoreDepth(restoredPlate);
            Require(saved.version == 7 && saved.RestoreMorph() == null && saved.RestoreGradient() == null &&
                saved.targetPorosityPercent == null && saved.boundaryMesh != null && saved.category == Catalog.Biomaterials &&
                restoredPlate.IsSolid == shape.IsSolid && (saved.outlineXY == null) == shape.IsSolid &&
                restoredPlate.VolumeMm3 == shape.VolumeMm3 && restored.FaceIndices.SequenceEqual(picked) &&
                restored.Targets.SequenceEqual(new double[] {73.5,58.25,80}) && restored.Centers.SequenceEqual(profile.Centers) &&
                restored.Widths.SequenceEqual(profile.Widths), "Depth control, selected faces or source representation changed.");
            var outputMesh = restoredPlate.BoundaryMesh;
            for (int j = 0; j < picked.Length; j++)
                Require(SameFace(mesh,picked[j],outputMesh,restored.FaceIndices[j]), "Selected physical face changed.");
            restored.Targets[0] = 2; restored.FaceIndices[0] = 0;
            Require(saved.RestoreDepth().Targets[0] == 73.5 && saved.depth.faceIndices[0] == picked[0],
                "Editing the restored profile modified the project data.");
            foreach (int n in new[] {2,4})
            {
                var alternative = new DepthProfile { FaceIndices = picked, Targets = Enumerable.Repeat(67.25,n).ToArray(),
                    Centers = new double[] {.2,.4,.7}.Take(n-1).ToArray(), Widths = new double[] {.05,.075,.1}.Take(n-1).ToArray() };
                ProjectFile.FromDepth(spec,false,shape,null,Catalog.All,alternative).Save(path);
                var result = ProjectFile.Read(path).RestoreDepth();
                Require(result.Targets.SequenceEqual(alternative.Targets) && result.Centers.SequenceEqual(alternative.Centers) &&
                    result.Widths.SequenceEqual(alternative.Widths) && result.FaceIndices.SequenceEqual(picked),
                    "Depth project changed " + n + " zones or their surface.");
            }

            if (!shape.IsSolid)
            {
                // External file: face and vertex tables in reverse order and triangles wound the other way.
                int n = mesh.Indices.Length / 3, vertices = mesh.Vertices.Length;
                var reverse = new MeshData { Vertices = mesh.Vertices.Reverse().ToArray(),
                    Indices = mesh.Indices.Reverse().Select(i => vertices-1-i).ToArray() };
                saved.boundaryMesh = ProjectMesh.FromMesh(reverse);
                saved.depth.faceIndices = Array.ConvertAll(picked, face => n-1-face);
                saved.Save(path);
                var external = ProjectFile.Read(path);
                var externalPlate = external.RestorePlate();
                var externalMesh = externalPlate.BoundaryMesh;
                var mapped = external.RestoreDepth(externalPlate);
                for (int i = 0; i < picked.Length; i++)
                    Require(SameFace(mesh,picked[i],externalMesh,mapped.FaceIndices[i]),
                        "Flat plate picked another physical triangle when its tables changed order.");
                Require(external.RestoreDepth(shape).FaceIndices.SequenceEqual(picked),
                    "Mapping an equivalent plate with a different face table changed its selection.");
                var changedContour = (double[])external.outlineXY.Clone();
                for (int i = 0; i < changedContour.Length; i += 2)
                    if (changedContour[i] == 4 && changedContour[i+1] == 8) changedContour[i] = 3.5;
                external.outlineXY = changedContour;
                MustReject(() => external.RestorePlate(), "wrong convex contour with the same bounds as the stored surface");
                external.outlineXY = saved.outlineXY;
                reverse.Vertices[0].X += .125;
                external.boundaryMesh = ProjectMesh.FromMesh(reverse);
                MustReject(() => external.RestoreDepth(shape), "conflicting selected surface and supplied plate");
            }

            var changes = new Action<ProjectFile>[] {
                f => f.version = 6, f => f.version = 9, f => f.depth = null, f => f.boundaryMesh = null,
                f => f.targetPorosityPercent = 70, f => f.surface = "Diamond", f => f.gradient = new ProjectGradient(),
                f => f.morph = new ProjectMorph(), f => f.depth.faceIndices = new int[0], f => f.depth.faceIndices[0] = -1,
                f => f.depth.faceIndices[0] = f.boundaryMesh.triangleCount, f => f.depth.faceIndices[1] = f.depth.faceIndices[0],
                f => f.depth.targetsPercent[0] = 0, f => f.depth.transitionCentersMm[0] = -.15,
                f => f.depth.transitionCentersMm[1] = f.depth.transitionCentersMm[0], f => f.depth.transitionWidthsMm = new double[0]
            };
            foreach (var change in changes)
            {
                var invalid = ProjectFile.FromDepth(spec,false,shape,null,null,data.depth.Definition());
                change(invalid);
                using (var stream = File.Create(path))
                    new DataContractJsonSerializer(typeof(ProjectFile)).WriteObject(stream, invalid);
                MustReject(() => ProjectFile.Read(path), "invalid external depth project");
            }
            MustReject(() => ProjectFile.FromDepth(spec,false,null,null,null,data.depth.Definition()), "depth mode on a box");
        }
    }

    static MeshData FinePrism()
    {
        // Closed flat prism with exactly as many triangles as the large reported STL.
        const int layers = 28092;
        double[] x = {0,8,8,0}, y = {0,0,8,8};
        var points = new V3[4*(layers+1)];
        var faces = new List<int>(3*(8*layers+4));
        faces.AddRange(new[] {0,2,1, 0,3,2});
        for (int z = 0; z <= layers; z++)
        {
            for (int j = 0; j < 4; j++)
            {
                int a = 4*z+j, b = 4*z+(j+1)%4;
                points[a] = new V3(x[j],y[j],(double)z/layers);
                if (z < layers)
                {
                    faces.Add(a); faces.Add(b); faces.Add(b+4);
                    faces.Add(a); faces.Add(b+4); faces.Add(a+4);
                }
            }
        }
        int last = 4*layers;
        faces.AddRange(new[] {last,last+1,last+2, last,last+2,last+3});
        return new MeshData { Vertices = points, Indices = faces.ToArray() };
    }

    static void CheckLargeProject(string path)
    {
        var source = Plate.FromBoundaryMesh(FinePrism());
        Require(!source.IsSolid && source.FaceCount == 224740, "Large STL input lost its source triangles.");
        int[] selection = {1,100005,224739};
        var profile = new DepthProfile { FaceIndices = selection, Targets = new double[] {65,70},
            Centers = new double[] {.5}, Widths = new double[] {.25} };
        var spec = MakeSpec(8);
        spec.ZMax = 1;
        var file = ProjectFile.FromDepth(spec,false,source,"large.stl",Catalog.All,profile);
        file.Save(path);
        var saved = ProjectFile.Read(path);
        var restored = saved.RestorePlate();
        var restoredProfile = saved.RestoreDepth(restored);
        Require(restored.FaceCount == source.FaceCount && restored.VolumeMm3 == source.VolumeMm3 &&
            restoredProfile.FaceIndices.SequenceEqual(selection), "Large portable project lost its geometry or selected faces.");
        var originalMesh = source.BoundaryMesh;
        var restoredMesh = restored.BoundaryMesh;
        foreach (int face in selection) Require(SameFace(originalMesh,face,restoredMesh,face),"Large source face changed.");

        // Counts and actual encoded lengths must agree before allocating the geometry arrays.
        saved.boundaryMesh.indicesInt32LE = "AAAA";
        using (var output = File.Create(path))
            new DataContractJsonSerializer(typeof(ProjectFile)).WriteObject(output, saved);
        MustReject(() => ProjectFile.Read(path), "truncated triangle array with a valid large facet count");
        var capacity = new ProjectMesh { triangleCount = Plate.MaxFacets, vertexCount = 3*Plate.MaxFacets };
        capacity.ValidateCounts();
        capacity.triangleCount++;
        MustReject(() => capacity.ValidateCounts(), "more triangles than the STL import limit");
        using (var oversized = File.Create(path)) oversized.SetLength(ProjectFile.MaxFileBytes+1);
        try { ProjectFile.Read(path); }
        catch (InvalidDataException e)
        {
            Require(e.Message.Contains("128"), "Oversized project was parsed before its byte length was checked.");
            return;
        }
        throw new InvalidDataException("Accepted project above the byte limit.");
    }

    static void CheckMorphPairs(string path, Plate solid)
    {
        var spec = MakeSpec(8);
        var pair = new MorphProfile { Axis=GradingAxis.Z, Center=4, Width=3.5, TargetPercent=69.75 };
        foreach (SurfaceKind start in Catalog.ForGroup(Catalog.All))
            foreach (SurfaceKind end in Catalog.ForGroup(Catalog.All))
            {
                spec.Kind = pair.FromKind = start;
                pair.ToKind = end;
                if (start == end)
                {
                    MustReject(() => ProjectFile.FromMorph(spec,false,solid,null,Catalog.All,pair), "identical morph endpoints");
                    continue;
                }
                ProjectFile.FromMorph(spec,false,solid,"втулка.stl",Catalog.All,pair).Save(path);
                var saved = ProjectFile.Read(path);
                var restored = saved.RestoreMorph();
                bool legacy = start == SurfaceKind.Gyroid && end == SurfaceKind.Diamond;
                Require(saved.version == (legacy ? 6 : 9) && saved.morph.toSurface == (legacy ? null : end.ToString()) &&
                    saved.ToSpec().Kind == start && restored.FromKind == start && restored.ToKind == end && !restored.ConnectedOnly &&
                    restored.Axis == pair.Axis && restored.Center == pair.Center && restored.Width == pair.Width &&
                    restored.TargetPercent == pair.TargetPercent, "Directed transition changed on save/reopen.");
                CheckBoundary(solid,saved.RestorePlate());
            }

        const string external = "{\"version\":9,\"surface\":\"Diamond\",\"min\":[0,0,0],\"max\":[8,8,8]," +
            "\"periodMm\":8,\"nominalWallMm\":1,\"samplesPerPeriod\":16,\"morph\":{\"axis\":\"X\"," +
            "\"centerMm\":4,\"widthMm\":3.5,\"targetPercent\":70,\"toSurface\":\"Gyroid\"}}";
        File.WriteAllText(path,external);
        var fromDisk = ProjectFile.Read(path);
        Require(fromDisk.RestorePlate() == null && fromDisk.RestoreMorph().ToKind == SurfaceKind.Gyroid &&
            fromDisk.ToSpec().Kind == SurfaceKind.Diamond, "Reverse transition in an external box project was lost.");
        foreach (string invalid in new[] { null, "", "1", "Diamond", "unknown" })
        {
            fromDisk.morph.toSurface = invalid;
            MustReject(() => fromDisk.Save(path), "missing, unknown or repeated endpoint");
        }
        Require(ProjectFile.Read(path).RestoreMorph().ToKind == SurfaceKind.Gyroid, "An invalid edit overwrote the valid pair.");
        foreach (SurfaceKind start in new[] { SurfaceKind.Gyroid, SurfaceKind.IWP })
        {
            spec.Kind = pair.FromKind = start;
            pair.ToKind = start == SurfaceKind.Gyroid ? SurfaceKind.Diamond : SurfaceKind.FischerKochS;
            pair.ConnectedOnly = true;
            ProjectFile.FromMorph(spec, false, solid, "втулка.stl", Catalog.All, pair).Save(path);
            var connected = ProjectFile.Read(path);
            Require(connected.version == 10 && connected.RestoreMorph().ConnectedOnly && !connected.RestoreMorph().BridgeBand &&
                connected.ToSpec().Kind == start && connected.RestoreMorph().ToKind == pair.ToKind,
                "A connected-part project lost its mode or endpoints.");
            CheckBoundary(solid, connected.RestorePlate());
            connected.version = 9;
            MustReject(() => connected.Save(path), "connected-only setting in a format that older readers ignore");
            pair.ConnectedOnly = false;
            pair.BridgeBand = true;
            ProjectFile.FromMorph(spec,false,solid,null,Catalog.All,pair).Save(path);
            var bridged = ProjectFile.Read(path);
            var bridgedProfile = bridged.RestoreMorph();
            Require(bridged.version == 11 && bridgedProfile.BridgeBand && bridgedProfile.ConnectedOnly &&
                    bridgedProfile.FromKind == start && bridgedProfile.ToKind == pair.ToKind, "Lost bridge mode on reopen.");
            bridged.version = 10;
            MustReject(() => bridged.Save(path), "bridgeBand in an older format");
            pair.BridgeBand = false;
            ProjectFile.FromMorph(spec, false, solid, null, Catalog.All, pair).Save(path);
            Require(ProjectFile.Read(path).version == (start == SurfaceKind.Gyroid ? 6 : 9) &&
                !File.ReadAllText(path).Contains("\"connectedOnly\""), "Legacy morph projects changed on opt-out.");
        }
    }

    static void CheckCatalogZoneProjects(string path, Plate solid)
    {
        var plate = Plate.FromOutline(new[] { new V3(0,0,0), new V3(8,0,0), new V3(8,8,0), new V3(0,8,0) },0,1);
        var axis = GradedProfile.FromZones(GradingAxis.X, new double[] {60,75}, new double[] {4}, new double[] {2});
        var depth = new DepthProfile { Targets=new double[] {61,72}, Centers=new double[] {.5},
            Widths=new double[] {.25}, FaceIndices=new[] {0,2} };
        foreach (SurfaceKind kind in Catalog.ForGroup(Catalog.All))
        {
            var spec = MakeSpec(8);
            spec.Kind = kind;
            foreach (Plate shape in new[] { null, solid, plate })
            {
                spec.ZMax = shape == null ? 8 : shape.ZMax;
                ProjectFile.FromGradient(spec,false,shape,null,Catalog.All,axis).Save(path);
                var saved = ProjectFile.Read(path);
                Require(saved.ToSpec().Kind == kind && saved.version == (kind == SurfaceKind.Gyroid ? 6 : 8),
                    "Axial zones lost family " + kind);
                CheckProfile(axis,saved);
                var region = saved.RestorePlate();
                Require(shape == null ? region == null : region.IsSolid == shape.IsSolid && region.VolumeMm3 == shape.VolumeMm3,
                    "Axial zone project lost its build region.");
                if (shape == null) continue;
                ProjectFile.FromDepth(spec,false,shape,null,Catalog.All,depth).Save(path);
                saved = ProjectFile.Read(path);
                var restored = saved.RestoreDepth(saved.RestorePlate());
                Require(saved.ToSpec().Kind == kind && saved.version == (kind == SurfaceKind.Gyroid ? 7 : 8) &&
                    saved.gradient == null && restored.FaceIndices.SequenceEqual(depth.FaceIndices) &&
                    restored.Targets.SequenceEqual(depth.Targets) && restored.Centers.SequenceEqual(depth.Centers) &&
                    restored.Widths.SequenceEqual(depth.Widths), "Depth zones lost their family or surface selection.");
            }
        }
    }

    static void CheckLocalRefinementProjects(string path, Plate shape)
    {
        var spec = MakeSpec(8);
        spec.LocalRefinement = true;
        var grade = MakeGradient(GradingAxis.Z,0,8);
        var morph = new MorphProfile { Axis=GradingAxis.Z, Center=4, Width=3, TargetPercent=70 };
        var depth = new DepthProfile {FaceIndices=new[]{0}, Targets=new[]{65.0,75.0},
            Centers=new[]{.5}, Widths=new[]{.2}};
        var files = new[] {
            ProjectFile.FromSpec(spec,false,shape,"domain.stl",null),
            ProjectFile.FromSpec(spec,false,shape,"domain.stl",null,67),
            ProjectFile.FromGradient(spec,false,shape,"domain.stl",null,grade),
            ProjectFile.FromDepth(spec,false,shape,"domain.stl",null,depth),
            ProjectFile.FromMorph(spec,false,shape,"domain.stl",null,morph)
        };
        foreach (var file in files)
        {
            file.Save(path);
            var restored=ProjectFile.Read(path);
            Require(restored.version==12 && restored.ToSpec().LocalRefinement && restored.ToSpec().Samples==16 &&
                    restored.targetPorosityPercent==file.targetPorosityPercent && restored.boundaryMesh!=null,
                    "Lost adaptive quality or domain during format-12 round trip.");
            if (file.gradient!=null) Require(restored.RestoreGradient().Targets.SequenceEqual(grade.Targets),"Lost gradient.");
            if (file.depth!=null) Require(restored.RestoreDepth().FaceIndices.SequenceEqual(depth.FaceIndices),"Lost depth selection.");
            if (file.morph!=null) Require(restored.RestoreMorph().ToKind==morph.ToKind,"Lost implicit Diamond target.");
            restored.localRefinement=false;
            MustReject(delegate {restored.ToSpec();},"v12 without refinement");
            restored.version=11;
            restored.localRefinement=true;
            MustReject(delegate {restored.ToSpec();},"v11 claiming refinement");
        }
        morph.BridgeBand=true;
        ProjectFile.FromMorph(spec,false,shape,"domain.stl",null,morph).Save(path);
        var bridge=ProjectFile.Read(path);
        Require(bridge.RestoreMorph().BridgeBand && bridge.RestoreMorph().ConnectedOnly,"Adaptive bridges were lost.");
        bridge.morph.connectedOnly=false;
        MustReject(delegate {bridge.ToSpec();},"v12 disconnected bridge mode");
        spec.LocalRefinement=false;
        ProjectFile.FromSpec(spec,false,shape,"domain.stl",null).Save(path);
        Require(!ProjectFile.Read(path).ToSpec().LocalRefinement && !File.ReadAllText(path).Contains("localRefinement"),
                "Uniform exports changed their public schema.");
    }

    static void CheckSingleBodyProjects(string path, Plate solid)
    {
        var contour = Plate.FromOutline(new[]{new V3(0,0,0),new V3(8,0,0),new V3(8,8,0),new V3(0,8,0)},0,2);
        foreach (Plate host in new[] { null, contour, solid })
        foreach (bool local in new[] { false, true })
        {
            var spec = MakeSpec(8);
            spec.Kind = SurfaceKind.I2Y;
            if (host != null) spec.ZMax = host.ZMax;
            spec.LocalRefinement = local;
            var project = ProjectFile.FromSingleBody(spec,host == null,host,"образец.stl",Catalog.Mechanics,70.25);
            project.Save(path);
            var restored = ProjectFile.Read(path);
            var shape = restored.RestorePlate();
            Require(restored.version == 13 && restored.singleBodyPorosity && restored.targetPorosityPercent == 70.25 &&
                restored.ToSpec().Kind == SurfaceKind.I2Y && restored.ToSpec().LocalRefinement == local &&
                restored.planeMode == (host == null), "Lost single-body mode, domain settings or target.");
            if (host != null)
                Require(shape != null && shape.VolumeMm3 == host.VolumeMm3 && shape.IsSolid == host.IsSolid,
                    "Single-body project lost its host geometry.");
            if (host == solid) CheckBoundary(solid,shape);
        }
        var basis = MakeSpec(8);
        foreach (var change in new Action<ProjectFile>[] {
            f => f.version = 4, f => f.version = 12, f => f.singleBodyPorosity = false,
            f => f.targetPorosityPercent = null, f => f.targetPorosityPercent = 100,
            f => f.gradient = new ProjectGradient(), f => f.morph = new ProjectMorph(), f => f.depth = new ProjectDepth(),
            f => f.outlineXY = new double[8] })
        {
            var malformed = ProjectFile.FromSingleBody(basis,false,solid,"solid.stl",Catalog.All,70);
            change(malformed);
            MustReject(delegate { malformed.ToSpec(); }, "inconsistent single-body payload");
        }
        var ordinary = ProjectFile.FromSpec(basis,false,solid,"solid.stl",Catalog.All,70);
        ordinary.Save(path);
        Require(!ProjectFile.Read(path).singleBodyPorosity && !File.ReadAllText(path).Contains("singleBodyPorosity"),
            "Writing ordinary porosity changed its schema.");
    }

    static void CheckAtomicSave(string path)
    {
        var project = ProjectFile.FromSpec(MakeSpec(8), false);
        project.Save(path);
        byte[] original = File.ReadAllBytes(path);
        project.periodMm = 9;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            bool blocked = false;
            try { project.Save(path); }
            catch (IOException) { blocked = true; }
            Require(blocked && File.ReadAllBytes(path).SequenceEqual(original),
                "A blocked save did not preserve the original project.");
        }

        using (var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var release = Task.Run(delegate { Thread.Sleep(80); reader.Dispose(); });
            try { project.Save(path); } finally { release.Wait(); }
        }
        Require(ProjectFile.Read(path).periodMm == 9, "Save failed after a temporary reader released the project.");

        string staged = path + ".stage";
        try
        {
            int attempts = 0;
            project.periodMm = 10;
            project.Save(staged);
            ProjectFile.ReplaceExisting(staged,path,delegate(string source, string target, string backup) {
                if (++attempts == 1) throw new IOException("ERROR_UNABLE_TO_REMOVE_REPLACED", unchecked((int)0x80070497));
                File.Replace(source,target,backup);
            });
            Require(attempts == 2 && ProjectFile.Read(path).periodMm == 10 && !File.Exists(staged + ".bak"),
                "Windows 1175 was not recovered or left a backup after success.");

            foreach (bool concurrentSave in new[] {false,true})
            {
                bool failed = false;
                try
                {
                    ProjectFile.ReplaceExisting(staged,path,delegate(string source, string target, string backup) {
                        File.Move(target,backup);
                        if (concurrentSave) File.WriteAllText(target,"concurrent writer");
                        throw new IOException("ERROR_UNABLE_TO_MOVE_REPLACEMENT_2", unchecked((int)0x80070499));
                    });
                }
                catch (IOException e) { failed = !concurrentSave || e.Message.Contains(staged + ".bak"); }
                Require(failed, "Partial replacement was reported as a successful save or lost the recovery path.");
                Require(ProjectFile.Read(concurrentSave ? staged + ".bak" : path).periodMm == 10,
                    "The original project was lost after a partial replacement.");
                if (concurrentSave) Require(File.ReadAllText(path) == "concurrent writer", "Rollback overwrote another writer.");
            }

            attempts = 0;
            try
            {
                ProjectFile.ReplaceExisting(staged,path,delegate {
                    attempts++;
                    throw new IOException("ERROR_DISK_FULL", unchecked((int)0x80070070));
                });
                throw new InvalidDataException("Non-transient save error was hidden.");
            }
            catch (IOException e)
            {
                Require(e.HResult == unchecked((int)0x80070070) && attempts == 1, "Unexpected retry for a permanent error.");
            }
        }
        finally { File.Delete(staged); File.Delete(staged + ".bak"); }
    }

    public static void Run(string outputPath)
    {
        string path = Path.ChangeExtension(outputPath, ".tpms.json");
        try
        {
            CheckAtomicSave(path);
            var tetra = new MeshData {
                Vertices = new[] {new V3(0,0,0), new V3(8,0,0), new V3(0,8,0), new V3(0,0,8)},
                Indices = new[] {0,2,1, 0,1,3, 0,3,2, 1,2,3}
            };
            var original = Plate.FromMesh(tetra);
            foreach (double? target in new double?[] { null, 70 })
            {
                var data = ProjectFile.FromSpec(MakeSpec(8), false, original, "tetra.stl", null, target);
                data.Save(path);
                var saved = ProjectFile.Read(path);
                var restored = saved.RestorePlate();
                Require(saved.version == 4 && saved.RestoreGradient() == null && saved.targetPorosityPercent == target && saved.outlineXY == null,
                    "Mesh project mode or porosity changed.");
                Require(restored.IsSolid && restored.BoundaryMesh.Indices.Length == 12 &&
                    Math.Abs(restored.VolumeMm3 - 512.0 / 6) < 1e-9, "Embedded solid changed.");

                saved.max[1] = 7;
                MustReject(delegate { saved.RestorePlate(); }, "inconsistent bounds");
                saved.max[1] = 8;
                saved.boundaryMesh.vertexCount = int.MaxValue;
                MustReject(delegate { saved.RestorePlate(); }, "unbounded vertex count");
                saved.boundaryMesh.vertexCount = tetra.Vertices.Length;
                string indices = saved.boundaryMesh.indicesInt32LE;
                saved.boundaryMesh.indicesInt32LE = indices.Substring(4);
                MustReject(delegate { saved.RestorePlate(); }, "truncated connectivity");
                byte[] bytes = Convert.FromBase64String(indices);
                bytes[0] = 127;
                saved.boundaryMesh.indicesInt32LE = Convert.ToBase64String(bytes);
                MustReject(delegate { saved.RestorePlate(); }, "triangle index outside vertices");
            }

            File.WriteAllText(path, "{\"version\":1,\"surface\":\"Gyroid\",\"min\":[0,0,0],\"max\":[8,8,8]," +
                "\"periodMm\":8,\"nominalWallMm\":1,\"samplesPerPeriod\":16}");
            var legacy = ProjectFile.Read(path);
            Require(legacy.RestorePlate() == null && legacy.RestoreGradient() == null && legacy.ToSpec().XMax == 8, "Version 1 box failed.");
            legacy.category = Catalog.Mechanics;
            Require(legacy.ToSpec().Kind == SurfaceKind.Gyroid && legacy.RestoreCategory(legacy.ToSpec().Kind) == Catalog.All,
                "Opening an earlier mechanics project must preserve Gyroid in the full catalog.");
            legacy.category = "Акустика помещений";
            Require(legacy.RestoreCategory(legacy.ToSpec().Kind) == Catalog.Acoustics,
                "A supported earlier category name was lost.");
            var reopened = ProjectFile.ReadAfterConfirmationAsync(path, delegate {
                legacy.periodMm = 10;
                legacy.Save(path);
                return true;
            }).GetAwaiter().GetResult();
            Require(reopened.periodMm == 10 && reopened.periodMm == ProjectFile.Read(path).periodMm,
                "Reopening the current project applied the old version after confirming Save.");
            // A canceled open must not even attempt to read the selected path.
            var canceled = ProjectFile.ReadAfterConfirmationAsync(path + ".absent", () => false).GetAwaiter().GetResult();
            Require(canceled == null, "Cancel unexpectedly opened the project.");
            var plate = Plate.FromOutline(new[] {new V3(0,0,0),new V3(8,0,0),new V3(8,8,0),new V3(0,8,0)},0,1);
            var plateSpec = MakeSpec(8);
            plateSpec.ZMax = 1;
            foreach (double? target in new double?[] {null,70})
            {
                ProjectFile.FromSpec(plateSpec,true,plate,"plate.stl",null,target).Save(path);
                var saved = ProjectFile.Read(path);
                Require(saved.version == (target.HasValue ? 3 : 2) && saved.RestoreGradient() == null &&
                    !File.ReadAllText(path).Contains("\"gradient\"") && saved.RestorePlate().Outline.Length == 4,
                    "Legacy plate project failed.");
            }
            foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
            {
                var box = MakeSpec(8);
                box.Kind = kind;
                ProjectFile.FromSpec(box, false, null, null, Catalog.All, 65).Save(path);
                var saved = ProjectFile.Read(path);
                Require(saved.surface == kind.ToString() && saved.ToSpec().Kind == kind &&
                    saved.targetPorosityPercent == 65 && saved.category == Catalog.All,
                    "Surface or control mode changed during project round trip.");
            }
            CheckGradientProjects(path,tetra);
            string source = path + ".stl";
            Plate imported;
            try
            {
                Geometry.WriteStl(tetra, source);
                imported = Plate.ReadStl(source);
            }
            finally { if (File.Exists(source)) File.Delete(source); }
            CheckVariableZonesAndMorph(path,imported);
            CheckMorphPairs(path,imported);
            CheckDepthProjects(path,tetra);
            CheckCatalogZoneProjects(path,imported);
            CheckLocalRefinementProjects(path,imported);
            CheckSingleBodyProjects(path,imported);
            CheckLargeProject(path);
            int families = Enum.GetValues(typeof(SurfaceKind)).Length;
            Console.WriteLine("Project versions 1-13, single-body porosity, local refinement, axial and depth zones, {0} directed family pairs, connected part, bridged band, portable 224740-facet selection and size limits passed.", families*(families-1));
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
}
