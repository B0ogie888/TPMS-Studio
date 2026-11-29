using System;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class LocalRefinementRegression
{
    static MeshData Box(V3 low,V3 high)
    {
        var vertices = new V3[8];
        for (int i=0; i<8; i++)
            vertices[i] = new V3((i&1)==0 ? low.X : high.X,
                                 (i&2)==0 ? low.Y : high.Y,
                                 (i&4)==0 ? low.Z : high.Z);
        return new MeshData { Vertices = vertices, Indices = new[]{
            0,2,3, 0,3,1, 4,5,7, 4,7,6, 0,1,5, 0,5,4, 2,6,7, 2,7,3, 0,4,6, 0,6,2, 1,3,7, 1,7,5 } };
    }

    internal static void Run(string stl, string flatExample)
    {
        CheckFamilies();
        CheckPlate(flatExample);
        // A narrow enclosed slit offset from the coarse planes and a sheet
        // thinner than the fine spacing exercise both host and field boundaries.
        var outside = Box(new V3(-4,-4,-4), new V3(4,4,4));
        var slit = Box(new V3(-2,-1.5,.08), new V3(2,1.5,.24));
        var host = Plate.FromMesh(new MeshData {
            Vertices = outside.Vertices.Concat(slit.Vertices).ToArray(),
            Indices = outside.Indices.Concat(slit.Indices.Select(i => i+8)).ToArray()
        });
        var spec = new Spec { XMin=-4, YMin=-4, ZMin=-4, XMax=4, YMax=4, ZMax=4,
            Period=6, Thickness=.18, Samples=24, Kind=SurfaceKind.Gyroid };
        var token = CancellationToken.None;
        var high = Geometry.Build(spec,host,token);
        spec.LocalRefinement = true;
        var local = Geometry.Build(spec,host,token);
        var stats = local.Refinement;
        if (stats == null || stats.RefinedCells == 0 || stats.CoarsePoreBlocks == 0 ||
            stats.BaseStepMm <= stats.MinStepMm || high.Refinement != null)
            throw new InvalidDataException("The thin sheet and open pore did not use two mesh levels.");
        Geometry.WriteStl(local,stl);
        var restored = Plate.ReadStl(stl);
        double highVolume = Porosity.MeshVolumeMm3(high,token);
        int highBodies = MorphBodies.Analyze(high, GradingAxis.Z, 0, 0, false, token).Before;
        int localBodies = MorphBodies.Analyze(restored.BoundaryMesh, GradingAxis.Z, 0, 0, false, token).Before;
        if (Math.Abs(restored.VolumeMm3-highVolume) > 1e-6*highVolume || localBodies!=highBodies)
            throw new InvalidDataException("The local STL lost fine-grid material or changed connectivity.");
        var cutsSlit = restored.Solid.Contains(new V3(0,0,.16));
        if (cutsSlit) throw new InvalidDataException("The export fills the enclosed slit.");
        try { Geometry.Build(spec,host,new CancellationToken(true)); }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Local refinement: thin sheet, internal pore, offset slit, STL round trip and cancellation passed.");
            return;
        }
        throw new InvalidDataException("The local build ignored cancellation.");
    }

    static void CheckFamilies()
    {
        var spec = new Spec { XMin=-2.2, YMin=-1.8, ZMin=-1.5, XMax=2.3, YMax=2.1, ZMax=1.9,
                              Period=4, Thickness=.22, Samples=24 };
        foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
        {
            spec.Kind=kind;
            spec.LocalRefinement=false;
            var uniform = Geometry.Build(spec,CancellationToken.None);
            spec.LocalRefinement=true;
            var local = Geometry.Build(spec,CancellationToken.None);
            if (!uniform.Vertices.SequenceEqual(local.Vertices) || !uniform.Indices.SequenceEqual(local.Indices))
                throw new InvalidDataException("Local classification changed a " + kind + " surface on the target grid.");
        }
    }

    static void CheckPlate(string path)
    {
        var host = Plate.ReadStl(path);
        if (host.IsSolid) throw new InvalidDataException("The planar regression needs an extruded contour.");
        var s = new Spec { XMin=host.XMin, YMin=host.YMin, ZMin=host.ZMin, XMax=host.XMax,
                           YMax=host.YMax, ZMax=host.ZMax, Period=8, Thickness=.9, Samples=24 };
        var uniform = Geometry.Build(s, host, CancellationToken.None);
        s.LocalRefinement = true;
        var local = Geometry.Build(s, host, CancellationToken.None);
        if (local.Refinement.RefinedCells==0 || !uniform.Vertices.SequenceEqual(local.Vertices) ||
            !uniform.Indices.SequenceEqual(local.Indices))
            throw new InvalidDataException("Local refinement changed the clipped planar contour or its caps.");
    }
}
