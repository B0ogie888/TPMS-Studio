using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class SolidRegression
{
    static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidDataException(message);
    }
    static Spec SpecFor(Plate shape)
    {
        return new Spec { Kind = SurfaceKind.Gyroid, Period = 6,        Thickness = .75,   Samples = 12,
                          XMin = shape.XMin,         XMax = shape.XMax, YMin = shape.YMin, YMax = shape.YMax,
                          ZMin = shape.ZMin,         ZMax = shape.ZMax };
    }
    static Plate Import(MeshData mesh, string path, double volume)
    {
        Geometry.WriteStl(mesh, path);
        var domain = Plate.ReadStl(path);
        Require(domain.IsSolid, "Volumetric shape was flattened on import.");
        Require(Math.Abs(domain.VolumeMm3 - volume) < 1e-6 * volume, "Incorrect original STL volume.");
        return domain;
    }
    static void CheckFill(Plate domain, double? target, Func<V3, bool> belongs, string path)
    {
        var spec = SpecFor(domain);
        var model = Porosity.Build(spec, domain, target, CancellationToken.None);
        double volume = StlRegression.VerifyExport(model.Mesh, spec, path);
        Require(volume > 0 && volume < domain.VolumeMm3, "Fill volume must be positive and below source volume.");
        Require(Math.Abs(volume - 1000 * model.MaterialCm3) < 1e-6 * volume, "Reported volume differs from STL.");
        if (target.HasValue)
            Require(Math.Abs(100 * (1 - volume / domain.VolumeMm3) - target.Value) <= .100001,
                    "Wrong calibrated solid porosity.");
        var points = model.Mesh.Vertices;
        for (int i = 0; i < model.Mesh.Indices.Length; i += 3)
        {
            V3 a = points[model.Mesh.Indices[i]], b = points[model.Mesh.Indices[i + 1]],
               c = points[model.Mesh.Indices[i + 2]];
            Require(belongs(a) && belongs(b) && belongs(c), "Fill protruded into a forbidden region.");
            var mid = new V3((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3, (a.Z + b.Z + c.Z) / 3);
            Require(belongs(mid), "A fill face crossed a forbidden region.");
        }
    }
    static MeshData RotatedSubdividedPlate()
    {
        double angle = 31.3 * Math.PI / 180, co = Math.Cos(angle), si = Math.Sin(angle);
        double[] xx = { -7, 7, 7, -7 }, yy = { -4, -4, 4, 4 };
        var p = new List<V3>();
        var f = new List<int>();
        const int n = 20;
        for (int z = 0; z <= 2; z += 2)
            for (int j = 0; j < n; j++)
            {
                int a = j / 5, b = (a + 1) % 4;
                double t = (j % 5) / 5.0;
                double x = xx[a] + t * (xx[b] - xx[a]), y = yy[a] + t * (yy[b] - yy[a]);
                p.Add(new V3(co * x - si * y, si * x + co * y, z));
            }
        p.Add(new V3(0, 0, 0));
        p.Add(new V3(0, 0, 2));
        for (int j = 0; j < n; j++)
        {
            int k = (j + 1) % n;
            f.AddRange(new[] { 2 * n, k, j, j, n + k, n + j, j, k, n + k, 2 * n + 1, n + j, n + k });
        }
        return new MeshData { Vertices = p.ToArray(), Indices = f.ToArray() };
    }

    static void CheckOutwardRounding(string path)
    {
        // ASCII STL can store these double bounds. Both caps round outward in binary STL.
        const double bottom = .100000003, top = 8.0000006;
        var footprint = new[] {new V3(0,0,0), new V3(8,0,0), new V3(8,8,0), new V3(0,8,0)};
        var box = Plate.FromOutline(footprint, 0, 1).BoundaryMesh;
        for (int i = 0; i < box.Vertices.Length; i++)
            box.Vertices[i].Z = box.Vertices[i].Z == 0 ? bottom : top;
        var source = Plate.FromMesh(box);
        var spec = SpecFor(source);
        spec.Period = 4; spec.Thickness = .5; spec.Samples = 16;
        Geometry.WriteStl(Geometry.Build(spec, source, CancellationToken.None), path);
        var exported = Plate.ReadStl(path);
        Require(exported.ZMin >= bottom && exported.ZMax <= top,
                "Float32 STL extends beyond a nonrepresentable source cap.");
    }

    public static void Run(string path, string sleevePath)
    {
        CheckOutwardRounding(path);
        var tetra =
            new MeshData { Vertices = new[] { new V3(0, 0, 0), new V3(9, 0, 0), new V3(0, 9, 0), new V3(0, 0, 9) },
                           Indices = new[] { 0, 2, 1, 0, 1, 3, 0, 3, 2, 1, 2, 3 } };
        var shape = Import(tetra, path, 729.0 / 6);
        CheckFill(shape, 68, p => p.X + p.Y + p.Z < 9.00002, path);

        shape = Import(PlateRegression.Frame(), path, (20 * 16 - 9 * 8) * 2);
        CheckFill(shape, 70, p => p.X <= 5.4 || p.X >= 13.6 || p.Y <= 4.4 || p.Y >= 11.6, path);

        shape = Import(PlateRegression.Cavity(), path, 530 - 265 * .16);
        CheckFill(shape, null, p => p.X <= -4 || p.X >= 1 || p.Y <= 8 || p.Y >= 10 || p.Z <= -2.35 || p.Z >= -1.65,
                  path);
        Geometry.WriteStl(RotatedSubdividedPlate(), path);
        var flat = Plate.ReadStl(path);
        Require(!flat.IsSolid && Math.Abs(flat.VolumeMm3 - 224) < .0001,
                "Rotated flat plate lost its exact contour path.");

        var endpoint = new Spec {
            Kind = SurfaceKind.Gyroid, XMax = 8, YMax = 8, ZMax = 2, Period = 8, Thickness = 1, Samples = 16
        };
        var limit = Porosity.Build(endpoint, null, 21.3, CancellationToken.None);
        Require(Math.Abs(limit.Percent - 21.3) <= .1, "Porosity endpoint within tolerance was rejected.");
        var sleeve = Plate.ReadStl(sleevePath);
        var dense = SpecFor(sleeve);
        dense.Period = 8;
        dense.Samples = 24;
        dense.Thickness = .81;
        StlRegression.VerifyExport(Geometry.Build(dense, sleeve, CancellationToken.None), dense, path);
        var fitted = Porosity.Build(dense, sleeve, 70, CancellationToken.None);
        double fittedVolume = StlRegression.VerifyExport(fitted.Mesh, dense, path);
        double sleevePercent = 100 * (1 - fittedVolume / sleeve.VolumeMm3);
        Require(Math.Abs(sleevePercent - 70) <= .100001, "High-detail sleeve missed target porosity.");
        Console.WriteLine("Tapered sleeve at 24 samples, nominal wall 0.81 mm and target 70%: {0:F4}%.",
                          sleevePercent);
        Console.WriteLine("Solid import, inclined boundary, through hole, internal cavity, endpoint and rotated " +
                          "contour: passed.");
    }
}
