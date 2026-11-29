using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class MorphBandBridgeRegression
{
    static readonly CancellationToken Token = CancellationToken.None;
    static readonly Spec Region = new Spec { XMin = -10, YMin = -10, ZMin = -10,
        XMax = 10, YMax = 10, ZMax = 10, Period = 8, Samples = 24 };

    static MeshData Box(double x0, double x1, double y0, double y1, double z0, double z1)
    {
        var v = new V3[8];
        for (int i = 0; i < 8; i++)
            v[i] = new V3((i & 1) == 0 ? x0 : x1, (i & 2) == 0 ? y0 : y1, (i & 4) == 0 ? z0 : z1);
        return new MeshData { Vertices = v, Indices = new[] {
            0,2,3, 0,3,1, 4,5,7, 4,7,6, 0,1,5, 0,5,4,
            2,6,7, 2,7,3, 0,4,6, 0,6,2, 1,3,7, 1,7,5 } };
    }

    static MeshData Join(MeshData a, MeshData b)
    {
        return new MeshData { Vertices = a.Vertices.Concat(b.Vertices).ToArray(),
            Indices = a.Indices.Concat(b.Indices.Select(i => i + a.Vertices.Length)).ToArray() };
    }

    static MeshData Ring()
    {
        var points = new List<V3>();
        foreach (double z in new[] { 0.0, 8.0 })
            foreach (double radius in new[] { 4.0, 2.0 })
                points.AddRange(new[] { new V3(-radius,-radius,z), new V3(radius,-radius,z),
                    new V3(radius,radius,z), new V3(-radius,radius,z) });
        var faces = new List<int>();
        for (int j = 0; j < 4; j++)
        {
            int k = (j + 1) % 4;
            Quad(faces,j,k,k+8,j+8);
            Quad(faces,j+4,j+12,k+12,k+4);
            Quad(faces,j+8,k+8,k+12,j+12);
            Quad(faces,j,j+4,k+4,k);
        }
        return new MeshData { Vertices = points.ToArray(), Indices = faces.ToArray() };
    }

    static void Quad(List<int> faces, int a, int b, int c, int d)
    {
        faces.AddRange(new[] { a, b, c, a, c, d });
    }

    static void AlreadyConnected(MeshData source)
    {
        MeshData checkedMesh = Plate.FromMesh(source).BoundaryMesh;
        int added, before;
        var result = MorphBandBridge.Connect(checkedMesh, Region, null, GradingAxis.Z, 2, 6, Token, out added, out before);
        if (before != 1 || added != 0 || result != checkedMesh)
            throw new Exception("A cavity or the inner wall of a ring was counted as detached material.");
    }

    static void LongFacets(GradingAxis axis)
    {
        var source = Join(Box(-2,-1,-1,1,0,8), Box(1,2,-1,1,0,8));
        if (axis == GradingAxis.X)
            source.Vertices = source.Vertices.Select(p => new V3(p.Z,p.X,p.Y)).ToArray();
        source = Plate.FromMesh(source).BoundaryMesh;
        var originalFaces = (int[])source.Indices.Clone();
        double volume = Porosity.MeshVolumeMm3(source,Token);
        int before, added;
        // Every side triangle extends beyond both cutting planes. An attachment
        // requires exactly representable coplanar subdivision inside that triangle.
        MeshData connected = MorphBandBridge.Connect(source,Region,null,axis,3,5,Token,out added,out before);
        if (before != 2 || added != 1 || !source.Indices.SequenceEqual(originalFaces) ||
            !(Porosity.MeshVolumeMm3(connected,Token) > volume))
            throw new Exception("Failed to add real material between clipped coarse faces.");
        string path = Path.Combine(Path.GetTempPath(),"tpms-band-coarse-"+Guid.NewGuid().ToString("N")+".stl");
        try
        {
            Geometry.WriteStl(connected,path);
            var restored = Plate.ReadStl(path).BoundaryMesh;
            var result = MorphBandBridge.Connect(restored,Region,null,axis,3,5,Token,out added,out before);
            if (before != 1 || added != 0 || result != restored)
                throw new Exception("Bridge connectivity changed after binary STL export.");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }

    internal static void Run()
    {
        LongFacets(GradingAxis.Z);
        LongFacets(GradingAxis.X);
        AlreadyConnected(Ring());
        AlreadyConnected(Join(Box(-4,4,-4,4,0,8),Box(-1,1,-1,1,3,5)));
    }
}
