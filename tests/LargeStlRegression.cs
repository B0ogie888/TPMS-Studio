using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class LargeStlRegression
{
    public static void Run(string inputPath, string outputPath)
    {
        CheckCompactShells();
        CheckObliqueCavity();
        CheckGyroid28(Path.Combine(Path.GetDirectoryName(inputPath),"gyroid-28.tpms.json"),outputPath);
        // The binary STL shipped by beta.5, including both disconnected pieces below a grid step.
        var input = Plate.ReadStl(inputPath);
        if (!input.IsSolid || input.FaceCount != 224740)
            throw new InvalidDataException("The reference export did not import at full resolution.");
        GradedRegression.Near(input.VolumeMm3, 1015.0294847154105, .00001, "Imported Gyroid volume");
        var spec = new Spec { Kind=SurfaceKind.Gyroid, Period=8, Thickness=1, Samples=16, XMin=input.XMin,
            XMax=input.XMax, YMin=input.YMin, YMax=input.YMax, ZMin=input.ZMin, ZMax=input.ZMax };
        var uniform = CheckBuild(input,spec,null,outputPath);
        StlContainmentRegression.Check(input,uniform);
        spec.Samples=24;
        var high = CheckBuild(input,spec,null,outputPath);
        StlContainmentRegression.Check(input,high);
        if (high.VolumeMm3 <= uniform.VolumeMm3)
            throw new InvalidDataException("High detail lost material compared with medium detail in the reference sleeve.");

        spec.Samples=16;
        spec.Period=6;
        CheckBuild(input,spec,70,outputPath);
        // At these parameters, float32 folds used to remain even after snapping near-boundary nodes.
        spec.Period=5; spec.Thickness=.6; spec.Samples=12;
        CheckBuild(input,spec,null,outputPath);
    }

    static void CheckGyroid28(string example, string output)
    {
        var spec = ProjectFile.Read(example).ToSpec();
        var original = Geometry.Build(spec,CancellationToken.None);
        double volume = Porosity.MeshVolumeMm3(original,CancellationToken.None);
        Geometry.WriteStl(original,output);
        var host = Plate.ReadStl(output);
        if (!host.IsSolid || host.FaceCount != 605472 || host.XMin != 0 || host.YMin != 0 || host.ZMin != 0 ||
            host.XMax != 28 || host.YMax != 28 || host.ZMax != 28)
            throw new InvalidDataException("The 605472-triangle Gyroid did not round-trip at full size.");
        GradedRegression.Near(host.VolumeMm3,volume,.000001,"Round-trip Gyroid volume");
        // On the six planar cube caps, nine diagonals used to have four incident faces.
        var nested = Porosity.Build(spec,host,null,CancellationToken.None);
        Geometry.WriteStl(nested.Mesh,output);
        var reopened = Plate.ReadStl(output);
        if (!(reopened.VolumeMm3 > 0 && reopened.VolumeMm3 < host.VolumeMm3))
            throw new InvalidDataException("The Gyroid inside the 28 mm STL did not reconstruct a smaller solid.");
        GradedRegression.Near(reopened.VolumeMm3,1000*nested.MaterialCm3,.000001,"Nested Gyroid volume");
        StlContainmentRegression.Check(host,reopened);
    }

    static void AddTetrahedron(List<V3> vertices, List<int> triangles, double x, double y, double z, double r)
    {
        int first = vertices.Count;
        vertices.AddRange(new[] { new V3(x+r,y+r,z+r), new V3(x-r,y-r,z+r),
                                  new V3(x-r,y+r,z-r), new V3(x+r,y-r,z-r) });
        foreach (int index in new[] { 0,2,1, 0,1,3, 0,3,2, 1,2,3 }) triangles.Add(first+index);
    }

    static double[][] RefinedAxes(SolidDomain domain, int budget)
    {
        double[] x = { -3,-2,-1,0,1,2,3,4,5,6,6.15 };
        double[] y = { -3,-2,-1,0,1,2,3 }, z = (double[])y.Clone();
        domain.RefineSmallShells(ref x,ref y,ref z,budget,CancellationToken.None);
        return new[] { x,y,z };
    }

    static double SampleAt(double[][] axes, double[] field, double x, double y, double z)
    {
        int i = Array.FindIndex(axes[0],v => Math.Abs(v-x)<1e-9);
        int j = Array.FindIndex(axes[1],v => Math.Abs(v-y)<1e-9);
        int k = Array.FindIndex(axes[2],v => Math.Abs(v-z)<1e-9);
        if (Math.Min(i,Math.Min(j,k)) < 0)
            throw new InvalidDataException("Refinement omitted a shell centre.");
        return field[i + axes[0].Length*(j + axes[1].Length*k)];
    }

    static void CheckCompactShells()
    {
        var vertices = new List<V3>();
        var faces = new List<int>();
        AddTetrahedron(vertices,faces,0,0,0,3);
        AddTetrahedron(vertices,faces,.12,-.12,.10,.03); // enclosed cavity
        AddTetrahedron(vertices,faces,6.12,-.12,0,.03); // disconnected solid
        var mesh = new MeshData { Vertices=vertices.ToArray(), Indices=faces.ToArray() };
        var source = Plate.FromMesh(mesh).Solid;
        const int budget = 1900;
        var dense = RefinedAxes(source,200000);
        int denseCells = (dense[0].Length-1)*(dense[1].Length-1)*(dense[2].Length-1);
        if (denseCells <= budget) throw new InvalidDataException("Fixture did not require compact refinement.");
        var axes = RefinedAxes(source,budget);
        int cells = (axes[0].Length-1)*(axes[1].Length-1)*(axes[2].Length-1);
        if (cells > budget) throw new InvalidDataException("Compact refinement exceeded its budget.");
        var field = source.Sample(axes[0],axes[1],axes[2],CancellationToken.None);
        if (SampleAt(axes,field,.12,-.12,.10) <= 0 || SampleAt(axes,field,6.12,-.12,0) >= 0 ||
            SampleAt(axes,field,0,0,0) >= 0)
            throw new InvalidDataException("The refined domain must distinguish the hole, the small solid and the main body.");

        for (int i=0; i<faces.Count; i+=3)
            faces.CopyTo(faces.Count-3-i,mesh.Indices,i,3);
        var reversed = RefinedAxes(Plate.FromMesh(mesh).Solid,budget);
        for (int axis=0; axis<3; axis++)
            if (!reversed[axis].SequenceEqual(axes[axis]))
                throw new InvalidDataException("Shell/triangle order changed the refinement planes.");

        try { RefinedAxes(source,360); }
        catch (ArgumentException) { return; }
        throw new InvalidDataException("An insufficient budget silently discarded a small shell.");
    }

    static void CheckObliqueCavity()
    {
        var vertices = new List<V3>();
        var faces = new List<int>();
        AddTetrahedron(vertices,faces,0,0,0,10);
        AddTetrahedron(vertices,faces,0,0,0,1);
        for (int i=4; i<vertices.Count; i++)
        {
            V3 p = vertices[i];
            double axis = 2.6*p.X;
            vertices[i] = new V3(.12+axis,.32+axis+.02*p.Y,.47+axis+.02*p.Z);
        }
        var solid = Plate.FromMesh(new MeshData { Vertices=vertices.ToArray(), Indices=faces.ToArray() }).Solid;
        // The void's bounding box contains 150 integer grid nodes, all outside the void.
        double[] x = Enumerable.Range(-10,21).Select(i => (double)i).ToArray();
        double[] y = (double[])x.Clone(), z = (double[])x.Clone();
        solid.RefineSmallShells(ref x,ref y,ref z,200000,CancellationToken.None);
        double[] field = solid.Sample(x,y,z,CancellationToken.None);
        if (SampleAt(new[] {x,y,z},field,.12,.32,.47) <= 0)
            throw new InvalidDataException("A diagonal cavity was treated as resolved from its bounding box alone.");
    }

    static Plate CheckBuild(Plate input, Spec spec, double? target, string path)
    {
        var result = Porosity.Build(spec,input,target,CancellationToken.None);
        double volume = StlRegression.VerifyExport(result.Mesh,spec,path);
        if (!(volume > 0 && volume < input.VolumeMm3))
            throw new InvalidDataException("The new Gyroid must occupy a part of the imported material.");
        GradedRegression.Near(volume,1000*result.MaterialCm3,1e-6,"Rebuilt STL volume");
        if (target.HasValue)
            GradedRegression.Near(100*(1-volume/input.VolumeMm3),target.Value,.10001,"Rebuilt STL porosity");
        // Reopen the written float32 triangles. This also checks self-intersection, including
        // folds that have balanced manifold edges but cross neighbouring triangles after rounding.
        var reopened = Plate.ReadStl(path);
        GradedRegression.Near(reopened.VolumeMm3,volume,.00001,"Reimported nested Gyroid volume");
        CheckBore(reopened.BoundaryMesh);
        Console.WriteLine("Reimported {0} triangles -> {1} triangles, period {2} mm, N{5}, material {3:F6} mm3, porosity {4:F4}%.",
            input.FaceCount,reopened.FaceCount,spec.Period,volume,result.Percent,spec.Samples);
        return reopened;
    }

    static double DistanceToEdgeSquared(V3 a, V3 b)
    {
        double dx=b.X-a.X, dy=b.Y-a.Y, squared=dx*dx+dy*dy;
        double t=squared==0 ? 0 : Math.Max(0,Math.Min(1,-(a.X*dx+a.Y*dy)/squared));
        double x=a.X+t*dx, y=a.Y+t*dy;
        return x*x+y*y;
    }

    static void CheckBore(MeshData mesh)
    {
        // The input bore is centred at (z/4,0) in each XY plane. Shear this axis to the
        // origin and measure each projected triangle, covering the complete height of the bore.
        var projected = Array.ConvertAll(mesh.Vertices,p => new V3(p.X-p.Z*.25,p.Y,0));
        for (int i=0; i<mesh.Indices.Length; i+=3)
        {
            V3 a=projected[mesh.Indices[i]], b=projected[mesh.Indices[i+1]], c=projected[mesh.Indices[i+2]];
            double ab=a.X*b.Y-a.Y*b.X, bc=b.X*c.Y-b.Y*c.X, ca=c.X*a.Y-c.Y*a.X;
            if ((ab>0 && bc>0 && ca>0) || (ab<0 && bc<0 && ca<0) ||
                Math.Min(DistanceToEdgeSquared(a,b),Math.Min(DistanceToEdgeSquared(b,c),DistanceToEdgeSquared(c,a))) < 2.7*2.7)
                throw new InvalidDataException("The nested STL obstructed the through hole.");
        }
    }
}
