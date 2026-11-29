using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using TpmsStudio;

internal static class PlateRegression
{
    private static readonly V3[] Footprint = {
        new V3(-13, 4, -3), new V3(7, 4, -3), new V3(7, 12, -3),
        new V3(2, 18, -3), new V3(-13, 18, -3)
    };

    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    private static void Quad(List<int> triangles, int a, int b, int c, int d)
    {
        triangles.AddRange(new[] { a, b, c, a, c, d });
    }

    private static V3[] Layers(V3[] polygon, double bottom, double top)
    {
        var result = new V3[polygon.Length * 2];
        for (int i = 0; i < polygon.Length; i++)
        {
            result[i] = new V3(polygon[i].X, polygon[i].Y, bottom);
            result[i + polygon.Length] = new V3(polygon[i].X, polygon[i].Y, top);
        }
        return result;
    }

    private static MeshData Prism(double bottom, double top)
    {
        int n = Footprint.Length;
        var faces = new List<int>();
        for (int i = 1; i < n - 1; i++)
            faces.AddRange(new[] { 0, i+1, i, n, n+i, n+i+1 });
        for (int i = 0; i < n; i++)
        {
            int j = (i + 1) % n;
            Quad(faces, i, j, n + j, n + i);
        }
        return new MeshData { Vertices = Layers(Footprint, bottom, top), Indices = faces.ToArray() };
    }

    // All faces meet in opposite pairs, including the sides of the through hole.
    // The interior boundary selects the volumetric import path.
    internal static MeshData Frame()
    {
        var xy = new[] {
            new V3(0,0,0), new V3(20,0,0), new V3(20,16,0), new V3(0,16,0),
            new V3(5,4,0), new V3(14,4,0), new V3(14,12,0), new V3(5,12,0)
        };
        var faces = new List<int>();
        for (int i = 0; i < 4; i++)
        {
            int j = (i + 1) % 4;
            Quad(faces, i, i+4, j+4, j);
            Quad(faces, i+8, j+8, j+12, i+12);
            Quad(faces, i, j, j+8, i+8);
            Quad(faces, j+4, i+4, i+12, j+12);
        }
        return new MeshData { Vertices = Layers(xy, -3, -1), Indices = faces.ToArray() };
    }

    internal static MeshData Cavity()
    {
        var outer = Prism(-3, -1);
        var inner = Prism(-2.5, -1.5);
        var points = new List<V3>(outer.Vertices);
        var faces = new List<int>(outer.Indices);
        int offset = points.Count;
        foreach (var p in inner.Vertices)
            points.Add(new V3(0.4 * p.X, 5 + 0.4 * p.Y, p.Z));
        for (int i = 0; i < inner.Indices.Length; i += 3)
            faces.AddRange(new[] { offset + inner.Indices[i], offset + inner.Indices[i+2], offset + inner.Indices[i+1] });
        return new MeshData { Vertices = points.ToArray(), Indices = faces.ToArray() };
    }

    private static void WriteAscii(MeshData mesh, string path)
    {
        using (var output = new StreamWriter(path, false, Encoding.ASCII))
        {
            output.WriteLine("solid coupon");
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                V3 a = mesh.Vertices[mesh.Indices[i]];
                V3 b = mesh.Vertices[mesh.Indices[i + 1]];
                V3 c = mesh.Vertices[mesh.Indices[i + 2]];
                V3 normal = V3.Cross(V3.Minus(b, a), V3.Minus(c, a));
                double length = Math.Sqrt(V3.Dot(normal, normal));
                output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "facet normal {0:R} {1:R} {2:R}", normal.X/length, normal.Y/length, normal.Z/length));
                output.WriteLine("  outer loop");
                foreach (var point in new[] { a, b, c })
                    output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "    vertex {0:R} {1:R} {2:R}", point.X, point.Y, point.Z));
                output.WriteLine("  endloop");
                output.WriteLine("endfacet");
            }
            output.WriteLine("endsolid coupon");
        }
    }

    private static void VerifyBounds(Plate plate)
    {
        Require(plate.XMin == -13 && plate.XMax == 7 && plate.YMin == 4 && plate.YMax == 18 &&
                plate.ZMin == -3 && plate.ZMax == -1, "Plate coordinate bounds changed on import.");
    }

    private static void VerifyFill(Plate plate, SurfaceKind kind, string path)
    {
        var spec = new Spec { Kind = kind, XMin = plate.XMin, XMax = plate.XMax, YMin = plate.YMin,
            YMax = plate.YMax, ZMin = plate.ZMin, ZMax = plate.ZMax, Period = 7, Thickness = 1, Samples = 12 };
        var mesh = Geometry.Build(spec, plate, CancellationToken.None);
        int diagonalTriangles = 0;
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            bool onDiagonal = true;
            for (int j = 0; j < 3; j++)
            {
                V3 p = mesh.Vertices[mesh.Indices[i+j]];
                // The chamfer joins (7, 12) to (2, 18); points above this line are outside.
                double distance = (6 * p.X + 5 * p.Y - 102) / Math.Sqrt(61);
                Require(distance < 2e-5, "Fill protrudes through the diagonal wall.");
                onDiagonal &= Math.Abs(distance) < 2e-5;
            }
            if (onDiagonal) diagonalTriangles++;
        }
        Require(diagonalTriangles > 0, "No material meets the diagonal wall.");
        StlRegression.VerifyExport(mesh, spec, path);
    }

    // These caps lie between float32 planes. The upper contour also recedes within
    // the permitted CAD tolerance, so using the original convex hull alone leaks.
    private static void VerifyStrictPlate(string path, double offsetX, double offsetY)
    {
        var input = Prism(9.0000004, 11.0000006);
        for (int i = 0; i < input.Vertices.Length; i++)
        {
            V3 p = input.Vertices[i];
            bool upper = i >= input.Vertices.Length/2;
            p.Z += (upper ? -1 : 1) * (p.X+13) * 3e-8;
            if (upper)
            {
                p.X = -2 + (p.X+2)*(1-1e-7);
                p.Y = 10 + (p.Y-10)*(1-1e-7);
            }
            input.Vertices[i] = new V3(p.X+offsetX, p.Y+offsetY, p.Z);
        }
        WriteAscii(input, path);
        var plate = Plate.ReadStl(path);
        Require(!plate.IsSolid && plate.ZMin == 9.0000004 && plate.ZMax == 11.0000006,
                "CAD plate classification or stored cap bounds changed.");
        var spec = new Spec { Kind=SurfaceKind.Gyroid, Period=7, Thickness=1, Samples=12,
            XMin=plate.XMin, XMax=plate.XMax, YMin=plate.YMin, YMax=plate.YMax, ZMin=plate.ZMin, ZMax=plate.ZMax };
        Geometry.WriteStl(Geometry.Build(spec, plate, CancellationToken.None), path);
        var origin = new V3[input.Indices.Length/3];
        var normal = new V3[origin.Length];
        for (int i = 0; i < origin.Length; i++)
        {
            origin[i] = input.Vertices[input.Indices[3*i]];
            normal[i] = V3.Cross(V3.Minus(input.Vertices[input.Indices[3*i+1]], origin[i]),
                                 V3.Minus(input.Vertices[input.Indices[3*i+2]], origin[i]));
        }
        using (var stl = new BinaryReader(File.OpenRead(path)))
        {
            stl.BaseStream.Position = 80;
            uint count = stl.ReadUInt32();
            Require(count > 0, "Empty plate export.");
            for (uint face = 0; face < count; face++)
            {
                stl.BaseStream.Position += 12;
                for (int k = 0; k < 3; k++)
                {
                    var p = new V3(stl.ReadSingle(), stl.ReadSingle(), stl.ReadSingle());
                    for (int i = 0; i < origin.Length; i++)
                        Require(V3.Dot(V3.Minus(p, origin[i]), normal[i]) <= 0,
                                "A float32 plate vertex lies beyond an ASCII STL supporting plane.");
                }
                stl.ReadUInt16();
            }
        }
    }

    private static void RejectUnrepresentableCaps()
    {
        double ulp = 1.0/32768;  // float32 spacing at 500 mm
        var plate = Plate.FromOutline(Footprint, 500+.4*ulp, 500+.6*ulp);
        var spec = new Spec { Kind=SurfaceKind.Gyroid, Period=7, Thickness=1, Samples=12,
            XMin=plate.XMin, XMax=plate.XMax, YMin=plate.YMin, YMax=plate.YMax, ZMin=plate.ZMin, ZMax=plate.ZMax };
        try { Geometry.Build(spec, plate, CancellationToken.None); }
        catch (ArgumentException error)
        {
            Require(error.Message.Contains("float32"), "Unrepresentable cap range lacks a coordinate diagnostic.");
            return;
        }
        throw new InvalidDataException("A plate without representable interior cap levels was generated.");
    }

    private static void MustReject(string label, string path)
    {
        try { Plate.ReadStl(path); }
        catch (InvalidDataException) { return; }
        catch (FormatException) { return; }
        catch (ArgumentException) { return; }
        catch (NotSupportedException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("Unexpectedly accepted " + label + ".");
    }

    public static void Run(string path)
    {
        VerifyStrictPlate(path, 0, 0);
        VerifyStrictPlate(path, 384.0000003, -168.0000004);
        RejectUnrepresentableCaps();
        var fixture = Prism(-3, -1);
        WriteAscii(fixture, path);
        var ascii = Plate.ReadStl(path);
        VerifyBounds(ascii);
        VerifyFill(ascii, SurfaceKind.Gyroid, path);
        Geometry.WriteStl(fixture, path);
        var binary = Plate.ReadStl(path);
        VerifyBounds(binary);
        var restored = Plate.FromOutline(binary.Outline, binary.ZMin, binary.ZMax);
        VerifyBounds(restored);
        foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
            VerifyFill(restored, kind, path);

        // CAD assemblies often write an independent solid/endsolid block for each shell.
        WriteAscii(fixture, path);
        string firstBlock = File.ReadAllText(path);
        var second = Prism(-3, -1);
        for (int i = 0; i < second.Vertices.Length; i++) second.Vertices[i].X += 30;
        WriteAscii(second, path);
        string blocks = firstBlock + File.ReadAllText(path);
        File.WriteAllText(path, blocks);
        var assembly = Plate.ReadStl(path);
        Require(assembly.IsSolid && Math.Abs(assembly.VolumeMm3 - 1060) < 1e-7, "Lost an ASCII solid block.");
        File.WriteAllText(path, blocks + "solid incomplete\n");
        MustReject("a truncated second ASCII solid", path);
        File.WriteAllText(path, blocks + "garbage after endsolid\n");
        MustReject("trailing ASCII garbage", path);

        Geometry.WriteStl(Prism(-3, 9), path);
        Require(Plate.ReadStl(path).IsSolid, "A tall solid must retain its three-dimensional boundary.");
        Geometry.WriteStl(Frame(), path);
        Require(Plate.ReadStl(path).IsSolid, "Through hole must select solid filling.");
        Geometry.WriteStl(Cavity(), path);
        Require(Plate.ReadStl(path).IsSolid, "Cavity must select solid filling.");

        Array.Resize(ref fixture.Indices, fixture.Indices.Length - 3);
        Geometry.WriteStl(fixture, path);
        MustReject("a mesh missing one facet", path);
        using (var file = File.OpenWrite(path)) file.SetLength(file.Length - 17);
        MustReject("a truncated binary STL", path);

        File.WriteAllText(path, "solid invalid\nfacet normal 0 0 1\nouter loop\nvertex nan 0 2\nendsolid invalid\n");
        MustReject("a malformed ASCII STL", path);
        Console.WriteLine("Plate STL import, clipped geometry, saved footprint and invalid input: passed.");
    }
}
