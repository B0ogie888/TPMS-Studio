using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class GradedRegression
{
    // Integral mean of max(s - cut, 0) over a triangle. s varies linearly
    // from sorted vertex values a,b,c. Similar triangles give the cubic terms.
    private static double MeanAbove(double a, double b, double c, double cut)
    {
        double mean = (a + b + c) / 3.0;
        if (cut <= a) return mean - cut;
        if (cut >= c) return 0;
        if (cut < b)
        {
            double d = cut - a;
            return mean - cut + d * d * d / (3 * (b - a) * (c - a));
        }
        double h = c - cut;
        return h * h * h / (3 * (c - a) * (c - b));
    }

    private static double Coordinate(V3 p, GradingAxis axis)
    {
        return axis == GradingAxis.X ? p.X : axis == GradingAxis.Y ? p.Y : p.Z;
    }

    private static void Swap(ref double a, ref double b) { double t = a; a = b; b = t; }

    internal static double[] ReadSlabs(string path, GradingAxis axis, List<double> lower, List<double> upper)
    {
        // Flux of e_axis * clamp(s-lo, 0, hi-lo) over the exported surface
        // equals the material volume in [lo,hi]. No mesh clipping or synthetic caps.
        var volumes = new double[lower.Count];
        var p = new V3[3];
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            input.BaseStream.Position = 80;
            uint count = input.ReadUInt32();
            for (int i = 0; i < count; i++)
            {
                input.BaseStream.Position += 12;
                for (int j = 0; j < 3; j++)
                    p[j] = new V3(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
                input.ReadUInt16();
                double area = 0.5 * Coordinate(V3.Cross(V3.Minus(p[1], p[0]), V3.Minus(p[2], p[0])), axis);
                if (area == 0) continue;
                double a = Coordinate(p[0], axis), b = Coordinate(p[1], axis), c = Coordinate(p[2], axis);
                if (a > b) Swap(ref a, ref b);
                if (b > c) Swap(ref b, ref c);
                if (a > b) Swap(ref a, ref b);
                for (int j = 0; j < volumes.Length; j++)
                {
                    if (c <= lower[j]) continue;
                    double span = upper[j] - lower[j];
                    if (a < upper[j])
                        span = MeanAbove(a, b, c, lower[j]) - MeanAbove(a, b, c, upper[j]);
                    volumes[j] += area * span;
                }
            }
        }
        return volumes;
    }

    internal static void Near(double actual, double expected, double tolerance, string name)
    {
        if (!(Math.Abs(actual - expected) <= tolerance))
            throw new InvalidDataException(String.Format("{0}: got {1:G10}, expected {2:G10} (+/- {3:G4}).", name, actual, expected, tolerance));
    }

    private static GradedProfile Profile(GradingAxis axis, double start, double length)
    {
        return new GradedProfile { Axis = axis, Center1 = start + 20 * length / 64,
            Center2 = start + 44 * length / 64, Width1 = length / 8, Width2 = length / 8,
            Target1 = 50, Target2 = 65, Target3 = 80 };
    }

    private static PorosityResult CheckModel(Spec spec, Plate shape, string shapePath, GradedProfile profile, string path, bool coupon)
    {
        var res = GradedStructures.Build(spec, shape, profile, CancellationToken.None);
        double all = StlRegression.VerifyExport(res.Mesh, spec, path, coupon);
        double start = Coordinate(new V3(spec.XMin, spec.YMin, spec.ZMin), profile.Axis);
        double end = Coordinate(new V3(spec.XMax, spec.YMax, spec.ZMax), profile.Axis);
        double region = Porosity.RegionVolumeMm3(spec, shape);
        Near(res.Percent, 100 * (1 - all / region), .00001, "Total porosity");
        var lo = new List<double> { start };
        var hi = new List<double>();
        var centers = profile.Centers;
        var widths = profile.Widths;
        for (int i = 0; i < centers.Length; i++)
        {
            hi.Add(centers[i] - widths[i] / 2);
            lo.Add(centers[i] + widths[i] / 2);
        }
        hi.Add(end);
        var report = res.Grading;
        if (report.ProfilePositionMm.Length == 0 || report.ProfilePercent.Length != report.ProfilePositionMm.Length)
            throw new InvalidDataException("Missing profile of the one-period moving window.");
        foreach (double center in report.ProfilePositionMm)
        {
            lo.Add(center - spec.Period/2);
            hi.Add(center + spec.Period/2);
            if (lo.Last() < start - 1e-8 || hi.Last() > end + 1e-8) throw new InvalidDataException("Window outside domain.");
        }
        var material = ReadSlabs(path, profile.Axis, lo, hi);
        var original = shape == null ? null : ReadSlabs(shapePath, profile.Axis, lo, hi);
        double[] targets = profile.Targets;
        if (report.PlateauPercent.Length != targets.Length || report.ThicknessMm.Length != targets.Length)
            throw new InvalidDataException("Report length differs from zone count.");
        for (int i = 0; i < material.Length; i++)
        {
            double domain = shape == null ? region * (hi[i]-lo[i])/(end-start) : original[i];
            double measured = 100 * (1 - material[i] / domain);
            if (i < targets.Length)
            {
                Near(report.PlateauPercent[i], measured, .00002, "Reported plateau porosity");
                Near(report.PlateauMaterialMm3[i], material[i], .00002, "Material in plateau");
                Near(report.PlateauVolumeMm3[i], domain, .00002, "Input volume in plateau");
                Near(measured, targets[i], 1, "STL porosity target for plateau " + (i + 1));
            }
            else Near(report.ProfilePercent[i-targets.Length], measured, .00002, "Window porosity");
        }
        if (coupon && targets.SequenceEqual(targets.OrderBy(v => v)))
        {
            for (int i = 1; i < report.ProfilePercent.Length; i++)
                if (!(report.ProfilePositionMm[i] > report.ProfilePositionMm[i-1]) ||
                    report.ProfilePercent[i] + .35 < report.ProfilePercent[i-1])
                    throw new InvalidDataException("The periodic coupon does not follow its graded profile.");
        }
        Console.WriteLine("Graded {0}, axis {1}: STL plateaus {2} %, {3} period-wide windows.",
            shape == null ? "box" : shape.IsSolid ? "solid" : "plate", profile.Axis,
            String.Join(" / ", report.PlateauPercent.Select(v => v.ToString("F3"))), report.ProfilePercent.Length);
        return res;
    }

    // Porosity alone cannot establish which family produced the requested density.
    // Compare vertices in the first plateau, clear of the transition and its neighbouring cells.
    internal static void CheckFirstPlateauGeometry(Spec spec, Plate shape, MeshData graded, double wall)
    {
        var uniform = Geometry.Build(spec.WithThickness(wall), shape, CancellationToken.None);
        double cut = spec.XMin + spec.Period / 4;
        var expected = new HashSet<V3>(uniform.Vertices.Where(p => p.X <= cut));
        if (expected.Count == 0 || !expected.SetEquals(graded.Vertices.Where(p => p.X <= cut)))
            throw new InvalidDataException("Wrong family geometry on the first plateau: " + spec.Kind);
    }

    static void CheckFamilies(string path)
    {
        var spec = new Spec { XMax=40, YMax=8, ZMin=2, ZMax=10, Period=8, Samples=16, Thickness=1 };
        var zones = GradedProfile.FromZones(GradingAxis.X, new double[] {50,80}, new double[] {20}, new double[] {8});
        foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
        {
            spec.Kind = kind;
            // Check the inverse calibration itself, before any corrective fit on the actual box.
            var cell = spec.WithThickness(new GradedCalibration(spec,CancellationToken.None).Wall(65));
            cell.XMax = cell.Period;
            var cellModel = Porosity.Build(cell,null,null,CancellationToken.None);
            Near(cellModel.Percent,65,.12,"Inverse unit-cell calibration for " + kind);
            var result = CheckModel(spec,null,null,zones,path,false);
            CheckFirstPlateauGeometry(spec,null,result.Mesh,result.Grading.ThicknessMm[0]);
        }
        spec.Kind = SurfaceKind.SchwarzP;
        var impossible = GradedProfile.FromZones(GradingAxis.X, new double[] {.01,75}, zones.Centers, zones.Widths);
        try { GradedStructures.Build(spec,null,impossible,CancellationToken.None); }
        catch (ArgumentException e)
        {
            if (e.Message.Contains("плато 1") && e.Message.Contains("диапазон")) return;
            throw;
        }
        throw new InvalidDataException("Accepted an unreachable axial target.");
    }

    public static void Run(string path, string sleevePath)
    {
        CheckFamilies(path);
        var spec = new Spec { Kind = SurfaceKind.Gyroid, XMax = 64, YMax = 8, ZMin = 2, ZMax = 10, Period = 8, Thickness = 1, Samples = 24 };
        var profile = Profile(GradingAxis.X, 0, 64);
        CheckModel(spec, null, null, profile, path, true);
        var extra = spec.WithThickness(1);
        extra.Samples = 16;
        extra.XMax = 40;
        CheckModel(extra, null, null, GradedProfile.FromZones(GradingAxis.X,
            new double[] { 80, 50 }, new double[] { 20 }, new double[] { 8 }), path, true);
        extra.XMax = 88;
        CheckModel(extra, null, null, GradedProfile.FromZones(GradingAxis.X,
            new double[] { 50, 75, 58, 80 }, new double[] { 20, 44, 68 }, new double[] { 8, 8, 8 }), path, true);
        var tooNarrow = GradedProfile.FromZones(GradingAxis.X, new double[] { 50, 65, 80, 58 },
            new double[] { 20, 44, 68 }, new double[] { 8, 8, .05 });
        bool namedThird = false;
        try { GradedGyroid.Build(extra, null, tooNarrow, CancellationToken.None); }
        catch (ArgumentException e) { namedThird = e.Message.Contains("3"); }
        if (!namedThird) throw new InvalidDataException("The third under-resolved transition was not identified.");

        var sleeve = Plate.ReadStl(sleevePath);
        var solidSpec = new Spec { Kind = SurfaceKind.Gyroid, XMin=sleeve.XMin, XMax=sleeve.XMax, YMin=sleeve.YMin,
            YMax=sleeve.YMax, ZMin=sleeve.ZMin, ZMax=sleeve.ZMax, Period=8, Thickness=1, Samples=16 };
        CheckModel(solidSpec, sleeve, sleevePath, Profile(GradingAxis.Z,sleeve.ZMin,sleeve.ZMax-sleeve.ZMin), path, false);

        var plate = Plate.ReadStl(Path.Combine(Path.GetDirectoryName(sleevePath), "chamfered-plate.stl"));
        var plateSpec = new Spec { Kind=SurfaceKind.Gyroid, XMin=plate.XMin, XMax=plate.XMax, YMin=plate.YMin,
            YMax=plate.YMax, ZMin=plate.ZMin, ZMax=plate.ZMax, Period=6, Thickness=1, Samples=16 };
        var plateProfile = Profile(GradingAxis.Y,plate.YMin,plate.YMax-plate.YMin);
        plateProfile.Target1=76; plateProfile.Target2=53; plateProfile.Target3=68;
        string boundaryPath = path + ".boundary.stl";
        try
        {
            Geometry.WriteStl(plate.BoundaryMesh, boundaryPath);
            CheckModel(plateSpec, plate, boundaryPath, plateProfile, path, false);
        }
        finally { if (File.Exists(boundaryPath)) File.Delete(boundaryPath); }

        // Shifted, partial periods ensure equal goals really follow the same path
        // as normal whole-domain fitting, including its treatment of clipped cells.
        spec.XMin = 2.75; spec.XMax = 12; spec.YMin = -10; spec.YMax = 24; spec.Samples = 12;
        profile = Profile(GradingAxis.Y, spec.YMin, spec.YMax-spec.YMin);
        for (int transition = 1; transition <= 2; transition++)
        {
            if (transition == 1) profile.Width1 = .05; else profile.Width2 = .05;
            bool rejected = false;
            try { GradedGyroid.Build(spec, null, profile, CancellationToken.None); }
            catch (ArgumentException) { rejected = true; }
            if (!rejected) throw new InvalidDataException("Unresolved transition " + transition + " was accepted.");
            profile = Profile(GradingAxis.Y, spec.YMin, spec.YMax-spec.YMin);
        }
        profile.Width1 = .05;
        profile.Target1 = profile.Target2 = profile.Target3 = 73;
        var graded = GradedGyroid.Build(spec, null, profile, CancellationToken.None);
        var uniform = Porosity.Build(spec, null, 73, CancellationToken.None);
        Geometry.WriteStl(graded.Mesh, path);
        byte[] result = File.ReadAllBytes(path);
        Geometry.WriteStl(uniform.Mesh, path);
        if (!result.SequenceEqual(File.ReadAllBytes(path))) throw new InvalidDataException("Equal goals changed the uniform STL.");
        foreach (int count in new[] { 2, 4 })
        {
            double[] centers = Enumerable.Range(1,count-1).Select(i=>spec.YMin+i*(spec.YMax-spec.YMin)/count).ToArray();
            var equal = GradedProfile.FromZones(GradingAxis.Y,Enumerable.Repeat(73.0,count).ToArray(),
                centers,Enumerable.Repeat(.05,count-1).ToArray());
            var same = GradedGyroid.Build(spec,null,equal,CancellationToken.None);
            Geometry.WriteStl(same.Mesh,path);
            if (!result.SequenceEqual(File.ReadAllBytes(path))) throw new InvalidDataException("Equal goals must reproduce uniform geometry at every zone count.");
        }

        bool cancelled = false;
        try { GradedGyroid.Build(spec, null, profile, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        if (!cancelled) throw new InvalidDataException("Cancelled graded build still ran.");
    }
}
