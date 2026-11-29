using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class FamilyComparisonRegression
{
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    static void CheckExport(FamilyComparisonSample sample, Spec original, Plate host, double target, string path)
    {
        var spec = original.WithThickness(original.Thickness);
        spec.Kind = sample.Kind;
        var regular = Porosity.Build(spec, host, target, CancellationToken.None);
        Require(sample.ThicknessMm == regular.ThicknessMm && (sample.Mesh.Refinement != null) == spec.LocalRefinement,
                "Comparison changed the fit or the grid mode.");
        double volume = StlRegression.VerifyExport(sample.Mesh, spec, path);
        var data = File.ReadAllBytes(path);
        Geometry.WriteStl(regular.Mesh, path);
        Require(data.SequenceEqual(File.ReadAllBytes(path)), "Comparison did not reproduce the normal STL for " + sample.Kind);
        double domain = host != null ? host.VolumeMm3
            : (spec.XMax-spec.XMin)*(spec.YMax-spec.YMin)*(spec.ZMax-spec.ZMin);
        double actual = 100 * (1 - volume/domain);
        Require(Math.Abs(actual - target) <= Porosity.TolerancePercent + 1e-6 &&
                Math.Abs(actual - sample.PorosityPercent) < 1e-5 &&
                Math.Abs(volume - sample.MaterialMm3) < 1e-7 * domain, "Wrong metrics in comparison of exported STL.");
    }

    static void CheckNestedBodyCount()
    {
        var hollow = PlateRegression.Cavity();
        var body = new FamilyComparisonSample(SurfaceKind.Gyroid,
            new PorosityResult(hollow, .5, Porosity.MeshVolumeMm3(hollow,CancellationToken.None) / 1000, 0), CancellationToken.None);
        Require(body.BodyCount == 1, "Counted the inner surface of a hollow body.");

        // A positive tetrahedron lies entirely inside the negative shell of the fixture.
        int offset = hollow.Vertices.Length;
        var nested = new MeshData {
            Vertices = hollow.Vertices.Concat(new[] {new V3(0,8,-2.1),new V3(.2,8,-2.1),new V3(0,8.2,-2.1),new V3(0,8,-1.9)}).ToArray(),
            Indices = hollow.Indices.Concat(new[] {0,2,1, 0,1,3, 0,3,2, 1,2,3}.Select(i => i+offset)).ToArray()
        };
        var restored = Plate.FromMesh(nested);
        var both = new FamilyComparisonSample(SurfaceKind.Gyroid,
            new PorosityResult(restored.BoundaryMesh,.5,restored.VolumeMm3 / 1000,0), CancellationToken.None);
        Require(both.BodyCount == 2 && Math.Abs(both.MaterialMm3 - (body.MaterialMm3 + .008 / 6)) < 1e-6,
                "Lost a material island enclosed by a cavity.");
        var shell = both.GetBodyMesh(1,CancellationToken.None);
        var island = both.GetBodyMesh(2,CancellationToken.None);
        Require(shell.Indices.Length == hollow.Indices.Length && island.Indices.Length == 12 &&
                Math.Abs(Plate.FromMesh(shell).VolumeMm3-body.MaterialMm3) < 1e-5 &&
                Math.Abs(Plate.FromMesh(island).VolumeMm3-.008/6) < 1e-6,
                "Selecting the hollow body filled its cavity or attached its inner island.");
        var onlyIsland = both.WithBodies(new[]{2},restored.VolumeMm3,CancellationToken.None);
        Require(!onlyIsland.IsBodyKept(1) && onlyIsland.IsBodyKept(2) && onlyIsland.BodyCount == 1 &&
                onlyIsland.GetBodyMesh(1,CancellationToken.None).Indices.Length == hollow.Indices.Length &&
                both == onlyIsland.WithBodies(new[]{2,1},restored.VolumeMm3,CancellationToken.None),
                "Could not inspect an excluded body or recover the exact original.");
    }

    static void CheckTiedIds()
    {
        // Right and left tetrahedra have exactly the same solid volume. Put the
        // right one first, then reverse the enumeration of all triangles.
        var points = new[] {new V3(0,0,0),new V3(1,0,0),new V3(0,1,0),new V3(0,0,1)};
        var faces = new[] {0,2,1,0,1,3,0,3,2,1,2,3};
        var mesh = new MeshData {Vertices=points.Select(p => new V3(3+p.X,p.Y,p.Z)).Concat(points).ToArray(),
            Indices=faces.Concat(faces.Select(i => i+4)).ToArray()};
        for (int pass=0; pass<2; pass++)
        {
            var sample = new FamilyComparisonSample(SurfaceKind.Gyroid,new PorosityResult(mesh,1,.001/3,70),CancellationToken.None);
            Require(sample.Bodies[0].SharePercent == 50 && sample.GetBodyMesh(1,CancellationToken.None).Vertices.Min(p => p.X) == 0,
                    "Facet ordering changed the rank of equal-volume bodies.");
            mesh.Indices = Enumerable.Range(0,8).Reverse().SelectMany(i => mesh.Indices.Skip(3*i).Take(3)).ToArray();
        }
    }

    static void CheckSleeveSelection(Plate host, string path)
    {
        var token = CancellationToken.None;
        var spec = new Spec { XMin=host.XMin,XMax=host.XMax,YMin=host.YMin,YMax=host.YMax,
            ZMin=host.ZMin,ZMax=host.ZMax,Period=8,Thickness=1,Samples=24 };
        var pair = FamilyComparison.Build(spec,host,SurfaceKind.I2Y,SurfaceKind.SchwarzP,70,token);
        var source = pair.First;
        double[] expected = {413.86302918,404.18188133,.00093792969,.00028079737};
        Require(source.Bodies.Count == 4 && Math.Abs(source.Bodies.Sum(b => b.SharePercent) - 100) < 1e-8,
                "Wrong body breakdown for the control sleeve.");
        for (int i=0; i<expected.Length; i++)
        {
            var b = source.Bodies[i];
            Require(b.Id == i+1 && Math.Abs(expected[i]-b.VolumeMm3) < 1e-6 &&
                    Math.Abs(Porosity.MeshVolumeMm3(source.GetBodyMesh(b.Id,token),token)-b.VolumeMm3)<1e-6,
                    "Body entry or its highlighted mesh differs from the independent reference for " + b.Id);
        }
        var two = pair.WithBodies(true,new[]{1,2},token);
        var largest = two.WithBodies(true,new[]{1},token);
        Require(two.First.BodyCount == 2 && largest.First.BodyCount == 1 && two.First.IsBodyKept(2) &&
                !largest.First.IsBodyKept(2) && largest.Second == pair.Second && largest.TargetPercent == 70 &&
                largest.DomainHost == host && two == two.WithBodies(true,new[]{2,1,2},token),
                "Unstable selection, mutated peer or lost common domain.");
        spec.Kind = SurfaceKind.I2Y;
        double exported = StlRegression.VerifyExport(largest.First.Mesh,spec,path,true);
        Require(Math.Abs(exported - expected[0]) < 1e-6 &&
                Math.Abs(exported-largest.First.MaterialMm3)<1e-6 &&
                Math.Abs(largest.First.PorosityPercent - 100*(1-exported/host.VolumeMm3))<1e-7 &&
                largest.First.ThicknessMm == source.ThicknessMm, "Selected STL, material or void fraction is stale.");
        var restored = largest.WithBodies(true,new[]{1,2,3,4},token);
        Require(restored.First == source && source.BodyCount == 4 && source.IsBodyKept(4),
                "Restoring all IDs did not recover the original mesh.");
        foreach (var invalid in new[] {new int[0],new[]{0},new[]{5},new[]{1,-2}})
        {
            try { largest.WithBodies(true,invalid,token); throw new InvalidDataException("Accepted an empty or invalid body selection."); }
            catch (ArgumentException) { }
        }
        try { largest.WithBodies(true,new[]{2},new CancellationToken(true)); throw new InvalidDataException("Accepted a cancelled edit."); }
        catch (OperationCanceledException) { }
        Console.WriteLine("Body editing: nested cavities, deterministic ties, four sleeve bodies, arbitrary subsets, restored original and single-body STL; largest {0:R} mm3, porosity {1:R}%.",
                          exported,largest.First.PorosityPercent);
    }

    static void CheckPlanarProject(string stl, string outlinePath)
    {
        var host = Plate.ReadStl(outlinePath);
        var spec = new Spec { XMin=host.XMin, XMax=host.XMax, YMin=host.YMin, YMax=host.YMax, ZMin=host.ZMin,
            ZMax=host.ZMax, Period=8, Thickness=.8, Samples=16, Kind=SurfaceKind.SchwarzP, LocalRefinement=true };
        string project = Path.ChangeExtension(stl, ".comparison.tpms.json");
        try
        {
            ProjectFile.FromSpec(spec,false,host,Path.GetFileName(outlinePath),Catalog.All,68).Save(project);
            var restored = ProjectFile.Read(project);
            var parsed = restored.ToSpec();
            var contour = restored.RestorePlate();
            Require(!contour.IsSolid && parsed.LocalRefinement, "Expected the local planar-contour branch.");
            var pair = FamilyComparison.Build(parsed,contour,SurfaceKind.Gyroid,SurfaceKind.I2Y,68,CancellationToken.None);
            CheckExport(pair.First,spec,host,68,stl);
            CheckExport(pair.Second,spec,host,68,stl);
        }
        finally { File.Delete(project); }
    }

    static void CheckUnreachableSecond()
    {
        // The crop contains the gyroid zero level while Schwarz P stays far from its zero level.
        var crop = new Spec { XMin=-.5, XMax=.5, YMin=-.5, YMax=.5, ZMin=-.5, ZMax=.5,
                              Period=8, Thickness=1, Samples=16, Kind=SurfaceKind.Diamond };
        var order = new List<SurfaceKind>();
        try
        {
            FamilyComparison.Build(crop,null,SurfaceKind.Gyroid,SurfaceKind.SchwarzP,65,CancellationToken.None,order.Add);
            throw new InvalidDataException("An unattainable second fit returned a comparison.");
        }
        catch (ArgumentException ex)
        {
            Require(order.SequenceEqual(new[] {SurfaceKind.Gyroid,SurfaceKind.SchwarzP}) &&
                    ex.Message.Contains(Catalog.Name(SurfaceKind.SchwarzP)) &&
                    crop.Kind == SurfaceKind.Diamond && crop.Thickness == 1, "Could not identify the failed second fit.");
        }
        foreach (double invalid in new[] {0, 100, double.NaN})
        {
            order.Clear();
            try
            {
                FamilyComparison.Build(crop,null,SurfaceKind.Gyroid,SurfaceKind.SchwarzP,invalid,CancellationToken.None,order.Add);
                throw new InvalidDataException("Accepted an invalid target in a family comparison.");
            }
            catch (ArgumentException) { Require(order.Count == 0, "Started building before validating the target."); }
        }
    }

    public static void Run(string path, string sleevePath, string outlinePath)
    {
        var box = new Spec { XMin=-8, XMax=8, YMin=-8, YMax=8, ZMin=-2, ZMax=6,
                             Kind=SurfaceKind.Neovius, Period=8, Thickness=1, Samples=16 };
        const double target = 70;
        var order = new List<SurfaceKind>();
        var pair = FamilyComparison.Build(box,null,SurfaceKind.Gyroid,SurfaceKind.I2Y,target,CancellationToken.None,order.Add);
        Require(order.SequenceEqual(new[] {SurfaceKind.Gyroid, SurfaceKind.I2Y}) && pair.TargetPercent == target &&
                pair.First.Kind == order[0] && pair.Second.Kind == order[1], "Family order or target changed.");
        Require(pair.First.BodyCount == 1 && pair.Second.BodyCount == 2, "Lost the two separate I2-Y networks.");
        CheckExport(pair.First,box,null,target,path);
        CheckExport(pair.Second,box,null,target,path);
        Require(box.Kind == SurfaceKind.Neovius && box.Thickness == 1, "Comparison altered the active specimen.");
        var domainCopy = pair.DomainSpec;
        domainCopy.XMax = 99;
        box.XMax = 12;
        Require(pair.DomainSpec.XMax == 8 && pair.DomainSpec.Kind == SurfaceKind.Neovius && pair.DomainHost == null,
                "Changing editor bounds or a returned specification invalidated the pore domain.");
        box.XMax = 8;

        var host = Plate.ReadStl(sleevePath);
        var sleeve = new Spec { XMin=host.XMin, XMax=host.XMax, YMin=host.YMin, YMax=host.YMax,
                                ZMin=host.ZMin, ZMax=host.ZMax, Period=8, Thickness=.8, Samples=12, LocalRefinement=true };
        var imported = FamilyComparison.Build(sleeve,host,SurfaceKind.Diamond,SurfaceKind.Gyroid,target,CancellationToken.None);
        Require(imported.DomainHost == host && imported.DomainSpec.LocalRefinement, "Did not retain the original imported domain.");
        CheckExport(imported.First,sleeve,host,target,path);
        CheckExport(imported.Second,sleeve,host,target,path);

        using (var stop = new CancellationTokenSource())
        {
            try
            {
                FamilyComparison.Build(box,null,SurfaceKind.Gyroid,SurfaceKind.I2Y,target,stop.Token,
                    kind => { if (kind == SurfaceKind.I2Y) stop.Cancel(); });
                throw new InvalidDataException("A cancelled second fit returned a partial comparison.");
            }
            catch (OperationCanceledException) { Require(box.Kind == SurfaceKind.Neovius,"Cancellation changed the editor family."); }
        }
        try
        {
            FamilyComparison.Build(box,null,SurfaceKind.Gyroid,SurfaceKind.Gyroid,target,CancellationToken.None);
            throw new InvalidDataException("Accepted a comparison of a family with itself.");
        }
        catch (ArgumentException) { }
        CheckNestedBodyCount();
        CheckTiedIds();
        CheckSleeveSelection(host,path);
        CheckUnreachableSecond();
        CheckPlanarProject(path,outlinePath);
        Console.WriteLine("Family comparison: box, solid and restored planar STL fits reproduced ordinary exports. Cavity, nested island, failed second fit and cancellation passed.");
    }
}
