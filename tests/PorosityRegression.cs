using System;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class PorosityRegression
{
    private static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    private static double CheckResult(Spec spec, Plate plate, double? target, double domainMm3, string path)
    {
        double originalThickness = spec.Thickness;
        var result = Porosity.Build(spec, plate, target, CancellationToken.None);
        Require(spec.Thickness == originalThickness, "Porosity solver changed the caller's wall thickness.");
        Require(result.ThicknessMm >= 0.01 && result.ThicknessMm <= 0.45 * spec.Period, "Invalid fitted thickness.");
        double measuredVolume = StlRegression.VerifyExport(result.Mesh, spec, path);
        double measuredPercent = 100 * (1-measuredVolume/domainMm3);
        Require(Math.Abs(result.MaterialCm3*1000 - measuredVolume) <= domainMm3 * 1e-7,
            "Reported material volume differs from STL.");
        Require(Math.Abs(result.Percent - measuredPercent) <= 1e-5, "Reported porosity differs from STL.");
        if (target.HasValue)
        {
            Require(Math.Abs(measuredPercent - target.Value) <= 0.100001, "Export missed the specified porosity.");
            Console.WriteLine("  target {0:0.###}%, exported {1:0.###}%, wall {2:0.#####} mm",
                target, measuredPercent, result.ThicknessMm);
        }
        else
        {
            var manual = Geometry.Build(spec, plate, CancellationToken.None);
            Require(result.ThicknessMm == originalThickness, "Manual wall thickness changed.");
            Require(manual.Indices.Length == result.Mesh.Indices.Length, "Manual build triangle count changed.");
            double referenceVolume = StlRegression.VerifyExport(manual, spec, path);
            Require(referenceVolume == measuredVolume, "Manual geometry no longer matches the original builder.");
        }
        return result.ThicknessMm;
    }

    private static void RejectTarget(Spec spec, double target)
    {
        double thickness = spec.Thickness;
        try { Porosity.Build(spec, null, target, CancellationToken.None); }
        catch (ArgumentException) { Require(spec.Thickness == thickness, "Failed fit changed the input."); return; }
        catch (InvalidOperationException) { Require(spec.Thickness == thickness, "Failed fit changed the input."); return; }
        throw new InvalidDataException("Unexpectedly accepted porosity " + target);
    }

    static void CheckSingleBody(Spec box, Plate plate, string path, string example)
    {
        var token = CancellationToken.None;
        var template = box.WithThickness(.55);
        var first = Porosity.BuildSingleBody(template,null,70,token);
        Require(first.SingleBody.WithinTolerance && Math.Abs(first.Percent-70) < .001 &&
            first.Mesh != null && template.Thickness == .55, "Single-body box fit failed.");
        template.Thickness = first.ThicknessMm;
        var replay = Porosity.BuildSingleBody(template,null,70,token);
        Require(replay.ThicknessMm == first.ThicknessMm && replay.Percent == first.Percent,
            "Reopening with the previous fitted wall changed the new fit.");
        var planar = new Spec { XMin=plate.XMin,XMax=plate.XMax,YMin=plate.YMin,YMax=plate.YMax,
            ZMin=plate.ZMin,ZMax=plate.ZMax,Period=7,Thickness=.7,Samples=12,LocalRefinement=true };
        var pair = FamilyComparison.Build(planar,plate,SurfaceKind.Gyroid,SurfaceKind.Diamond,70,token,null,true);
        Require(pair.First.SingleBody.WithinTolerance && pair.Second.SingleBody.WithinTolerance &&
                pair.First.BodyCount == 1 && pair.Second.BodyCount == 1 && pair.First.Mesh.Refinement != null,
                "Single-body comparison failed on an imported planar region.");
        var host = Plate.ReadStl(Path.Combine(Path.GetDirectoryName(example),"tapered-sleeve.stl"));
        var sleeve = new Spec { XMin=host.XMin,XMax=host.XMax,YMin=host.YMin,YMax=host.YMax,
            ZMin=host.ZMin,ZMax=host.ZMax,Kind=SurfaceKind.I2Y,Period=8,Thickness=1,Samples=24 };
        // Two interleaved networks merge near 1.59 mm. A 50% target falls in that jump.
        var gap = Porosity.BuildSingleBody(sleeve,host,50,token);
        var report = gap.SingleBody;
        Require(!report.WithinTolerance && report.BodiesBefore > 1 && report.NearestBelowPercent < 34 &&
                report.NearestAbovePercent > 65 && gap.Percent == report.NearestAbovePercent && gap.Percent < 67,
                "A gap between disconnected and merged geometry lost its usable nearest sample.");
        double volume = StlRegression.VerifyExport(gap.Mesh,sleeve,path,true);
        Require(Math.Abs(gap.Percent - 100*(1-volume/host.VolumeMm3)) < 1e-7 &&
                Math.Abs(volume - 1000*gap.MaterialCm3) < 1e-6, "Single-body fallback did not export what was measured.");
        try { Porosity.BuildSingleBody(box,null,70,new CancellationToken(true)); }
        catch (OperationCanceledException) { Console.WriteLine("Single-body box, planar comparison, cancellation and sleeve topology gap passed."); return; }
        throw new InvalidDataException("A cancelled single-body fit produced a result.");
    }

    public static void Run(string path, string example)
    {
        var box = new Spec { Kind=SurfaceKind.Gyroid, XMin=-3, XMax=9, YMin=2, YMax=10, ZMin=-2, ZMax=2,
            Period=6, Thickness=0.7, Samples=12 };
        const double boxMm3 = 12*8*4;
        CheckResult(box, null, null, boxMm3, path);
        double thicker = CheckResult(box, null, 62.5, boxMm3, path);
        double thinner = CheckResult(box, null, 82.5, boxMm3, path);
        Require(thinner < thicker, "Increasing porosity did not reduce thickness.");
        foreach (double invalid in new[] {0, 100, -5, 105, double.NaN, double.PositiveInfinity})
            RejectTarget(box, invalid);

        var plate = Plate.ReadStl(example);
        var coupon = new Spec { XMin=plate.XMin, XMax=plate.XMax, YMin=plate.YMin, YMax=plate.YMax,
            ZMin=plate.ZMin, ZMax=plate.ZMax, Period=7, Thickness=0.65, Samples=12 };
        // Known specimen: 20 x 14 mm minus a 5 x 6 mm triangular corner, extruded 2 mm.
        const double plateMm3 = (20*14 - 5*6/2)*2;
        foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
        {
            coupon.Kind = kind;
            CheckResult(coupon, plate, 70.25, plateMm3, path);
        }

        // This crop misses the zero level. The thinnest wall is empty; an intermediate wall crosses it.
        var crop = new Spec { Kind=SurfaceKind.SchwarzP, XMin=1.3, XMax=1.5, YMin=1.3, YMax=1.5,
            ZMin=1.3, ZMax=1.5, Period=8, Thickness=1, Samples=12 };
        CheckResult(crop, null, 50, 0.2*0.2*0.2, path);

        // At this period even the thinnest permissible wall occupies appreciable volume.
        var limited = new Spec { Kind=SurfaceKind.Gyroid, XMax=0.2, YMax=0.2, ZMax=0.1,
            Period=0.1, Thickness=0.02, Samples=12 };
        RejectTarget(limited, 99.5);
        var nearest = Porosity.BuildSingleBody(limited,null,99.5,CancellationToken.None);
        Require(!nearest.SingleBody.WithinTolerance && nearest.Percent == nearest.SingleBody.NearestBelowPercent &&
                !nearest.SingleBody.NearestAbovePercent.HasValue, "Reported an unmeasured above-target body for a limited domain.");
        CheckSingleBody(box,plate,path,example);
        try { Porosity.Build(box, null, 60, new CancellationToken(true)); }
        catch (OperationCanceledException) { Console.WriteLine("Porosity regression passed."); return; }
        throw new InvalidDataException("Cancelled fit produced a result.");
    }
}
