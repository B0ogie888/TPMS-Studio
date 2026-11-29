using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class MorphClearanceRegression
{
    static MeshData Box(double x0, double x1, double y0, double y1, double z0, double z1)
    {
        var p = new V3[8];
        for (int i = 0; i < 8; i++)
            p[i] = new V3((i & 1) == 0 ? x0 : x1, (i & 2) == 0 ? y0 : y1, (i & 4) == 0 ? z0 : z1);
        return new MeshData { Vertices = p, Indices = new[] { 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4,
                                                              2, 6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5 } };
    }

    static MeshData Join(MeshData a, MeshData b)
    {
        var points = new List<V3>(a.Vertices);
        points.AddRange(b.Vertices);
        var indices = new List<int>(a.Indices);
        foreach (int i in b.Indices)
            indices.Add(i + a.Vertices.Length);
        return new MeshData { Vertices = points.ToArray(), Indices = indices.ToArray() };
    }
    static MeshData Neck(double neckHalf = .15, double centerX = .07, double middleZ = 4)
    {
        var vertices = new List<V3>();
        var indices = new List<int>();
        double[] height = { 0, middleZ - .7, middleZ - .7, middleZ + .7, middleZ + .7, 8 };
        double[] half = { 2, 2, neckHalf, neckHalf, 2, 2 };
        double[] sx = { -1, 1, 1, -1 }, sy = { -1, -1, 1, 1 };
        for (int i = 0; i < height.Length; i++)
        {
            for (int j = 0; j < 4; j++)
                vertices.Add(new V3(centerX + half[i] * sx[j], .23 + half[i] * sy[j], height[i]));
            if (i == 0)
                continue;
            int k = 4 * (i - 1);
            for (int j = 0; j < 4; j++)
            {
                int u = k + j, v = k + (j + 1) % 4;
                indices.AddRange(new[] { u, v, v + 4, u, v + 4, u + 4 });
            }
        }
        int end = vertices.Count - 4;
        indices.AddRange(new[] { 0, 2, 1, 0, 3, 2, end, end + 1, end + 2, end, end + 2, end + 3 });
        return new MeshData { Vertices = vertices.ToArray(), Indices = indices.ToArray() };
    }
    static void Require(bool ok, string message)
    {
        if (!ok)
            throw new InvalidDataException(message);
    }

    static void ExpectRejected(Action action, string name)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidDataException("Expected an invalid coordinate path to be rejected: " + name);
    }

    static void CheckSuppliedPolyline()
    {
        var token = CancellationToken.None;
        var box = Box(-1, 1, -1, 1, 0, 8);
        var points = new[] { new V3(.1, 0, 2), new V3(.875, .1, 4), new V3(.02, 0, 6) };
        var result = MorphClearance.VerifyPath(box, GradingAxis.Z, 2, 6, points, token);
        Require(result.StepMm == 0 && result.UpperStepMm == 0 && double.IsPositiveInfinity(result.UpperDiameterMm) &&
                result.Classify(3) == ClearanceStatus.Uncertain, "A single route cannot rule out other wider routes.");
        Require(result.LowerDiameterMm > .249999 && result.LowerDiameterMm <= .25 &&
                Math.Abs(result.PathDiameterMm-.25) < 1e-12, "Incorrect certificate for a supplied bent path.");
        Require(result.Bottleneck.Equals(points[1]) && Math.Abs(result.NearestSurface.X-1) < 1e-12 &&
                Math.Abs(result.NearestSurface.Y-.1) < 1e-12 && Math.Abs(result.NearestSurface.Z-4) < 1e-12,
                "The bottleneck marker and its nearest wall must belong to the supplied path.");
        Require(result.Path.Length == points.Length && !ReferenceEquals(points, result.Path), "Expected a path snapshot.");
        for (int i = 0; i < points.Length; i++)
            Require(points[i].Equals(result.Path[i]), "The supplied route moved during verification.");
        points[1] = new V3();
        Require(result.Path[1].X == .875, "Mutating caller data changed a verified route.");

        var start = new V3(0,0,2);
        var finish = new V3(0,0,6);
        Action<V3[]> verify = p => MorphClearance.VerifyPath(box, GradingAxis.Z, 2, 6, p, token);
        ExpectRejected(() => verify(null), "null path");
        ExpectRejected(() => verify(new[] {start}), "one point");
        ExpectRejected(() => verify(new V3[100001]), "point budget");
        ExpectRejected(() => verify(new[] {finish, start}), "reversed endpoints");
        ExpectRejected(() => verify(new[] {new V3(0,0,2+1e-9), finish}), "missed source plane");
        ExpectRejected(() => verify(new[] {start, new V3(0,0,6-1e-9)}), "missed destination plane");
        ExpectRejected(() => verify(new[] {start, new V3(0,0,1.9), finish}), "leaves the slab");
        ExpectRejected(() => verify(new[] {start, new V3(double.NaN,0,4), finish}), "NaN");
        ExpectRejected(() => verify(new[] {start, new V3(0,double.PositiveInfinity,4), finish}), "infinite coordinate");
        ExpectRejected(() => verify(new[] {start, new V3(1.2,0,4), finish}), "exterior vertex");
        ExpectRejected(() => verify(new[] {start, new V3(1,0,4), finish}), "touches material boundary");
        var hollow = Join(box,Box(-.3,.3,-.3,.3,3.6,4.2));
        ExpectRejected(() => MorphClearance.VerifyPath(hollow, GradingAxis.Z, 2, 6, new[] {start,finish}, token),
                       "edge crosses a hidden cavity between interior endpoints");
        bool cancelled = false;
        try { MorphClearance.VerifyPath(box, GradingAxis.Z, 2, 6, new[] {start,finish}, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Require(cancelled, "Verification ignored cancellation.");
    }

    static void CheckUpperSeparator(MeshData mesh, double actual, string name)
    {
        var solid = Plate.InspectOutput(mesh, CancellationToken.None, null);
        var grid = new ClearanceGrid(solid, GradingAxis.Z, 2, 6, .10, CancellationToken.None);
        var result = new MorphClearanceResult { FromMm = 2, ToMm = 6, Path = new V3[0] };
        grid.Run(result);
        Require(result.LowerDiameterMm > .24, "Expected a certified starting witness on " + name);
        double coarse = result.UpperDiameterMm;
        // Supply only a weaker known certificate. The separator must still bound
        // alternative routes, including a different bridge with a larger bore.
        result.LowerDiameterMm = .24;
        grid.RefineUpper(result);
        Require(result.UpperDiameterMm >= actual - 1e-10 && result.UpperDiameterMm < coarse - .02,
                "Refined upper bound missed or failed to narrow the analytic " + name);
        Console.WriteLine("Clearance separator {0}: exact {1:F3}, upper {2:F5} -> {3:F5} mm.", name, actual, coarse,
                          result.UpperDiameterMm);
    }

    static void CheckRequestedDiameter()
    {
        var token = CancellationToken.None;
        var box = Box(-1, 1, -1, 1, 0, 8);
        var fit = MorphClearance.CheckDiameter(box, GradingAxis.Z, 2, 6, 1.76, null, token);
        Require(fit.Classify(1.76) == ClearanceStatus.Pass && fit.Path.Length > 1, "Missing path through solid bar.");
        var copy = fit.Copy();
        copy.ExcludeAt(2.5);
        Require(copy.Classify(2.5) == ClearanceStatus.Fail && double.IsPositiveInfinity(fit.ExcludedDiameterMm),
                "A strict exclusion or copying a result corrupted a previous certificate.");
        var equality = new MorphClearanceResult {UpperDiameterMm = 2.5};
        Require(equality.Classify(2.5) == ClearanceStatus.Uncertain, "An inclusive bound falsely rejected equality.");
        equality.ExcludeAt(2.5);
        Require(equality.Classify(2.5) == ClearanceStatus.Fail && equality.Classify(2.499) == ClearanceStatus.Uncertain,
                "A proof at an exact threshold must not reject smaller diameters.");
        var split = Join(Box(-1,1,-1,1,0,3.9), Box(-1,1,-1,1,4.1,8));
        var miss = MorphClearance.CheckDiameter(split, GradingAxis.Z, 2, 6, 1.76, fit, token);
        Require(miss.Classify(1.76) == ClearanceStatus.Fail && miss.Path.Length == 0,
                "A witness from another mesh was trusted.");
        var pair = Join(Neck(.15, -2.37, 3.3), Neck(.23, 2.52, 4.8));
        var seed = MorphClearance.Analyze(pair, GradingAxis.Z, 2, 6, .3, token);
        var tooLarge = MorphClearance.CheckDiameter(pair, GradingAxis.Z, 2, 6, .468, seed, token);
        Require(tooLarge.Classify(.468) == ClearanceStatus.Fail && tooLarge.Classify(.46) != ClearanceStatus.Fail,
                "The adaptive graph must account for the larger of two competing necks.");
        var through = MorphClearance.CheckDiameter(pair, GradingAxis.Z, 2, 6, .45, tooLarge, token);
        Require(through.Classify(.45) == ClearanceStatus.Pass && through.Classify(.468) == ClearanceStatus.Fail,
                "Finding the alternate route discarded the global exclusion.");
        ExpectRejected(() => MorphClearance.CheckDiameter(box,GradingAxis.Z,2,6,double.NaN,null,token),
                       "non-finite diameter");
        ExpectRejected(() => MorphClearance.CheckDiameter(box,GradingAxis.Z,2,6,0,null,token), "zero diameter");
    }

    public static void Run()
    {
        CheckSuppliedPolyline();
        CheckRequestedDiameter();
        var box = Box(-1, 1, -1, 1, 0, 8);
        var r = MorphClearance.Analyze(box, GradingAxis.Z, 2, 6, .23, CancellationToken.None);
        Require(r.LowerDiameterMm <= 2 && r.UpperDiameterMm >= 2 && r.Classify(1.98) == ClearanceStatus.Pass &&
                    r.Classify(2.01) == ClearanceStatus.Fail,
                "Wrong clearance certificate for 2 mm square bar.");
        Require(r.Path.Length >= 2 && r.Path[0].Z == 2 && r.Path[r.Path.Length - 1].Z == 6, "Wrong plateau endpoints.");
        foreach (var p in r.Path)
        {
            double clear = Math.Min(1 - Math.Abs(p.X), Math.Min(1 - Math.Abs(p.Y), Math.Min(p.Z, 8 - p.Z)));
            Require(2 * clear >= r.LowerDiameterMm, "Certified path intersects the sides of the square bar.");
        }
        var d = V3.Minus(r.Bottleneck, r.NearestSurface);
        Require(Math.Abs(r.PathDiameterMm - 2 * Math.Sqrt(V3.Dot(d, d))) < 1e-10, "Incorrect nearest surface marker.");
        var disjoint = Join(Box(-2, 2, -2, 2, 0, 3.9999), Box(-2, 2, -2, 2, 4.0001, 8));
        r = MorphClearance.Analyze(disjoint, GradingAxis.Z, 2, 6, .35, CancellationToken.None);
        Require(r.UpperDiameterMm == 0 && r.Path.Length == 0 && r.Classify(.001) == ClearanceStatus.Fail,
                "A subgrid break between separate bodies was bridged.");
        var narrow = Box(-1, 1, -.015, .015, 0, 8);
        r = MorphClearance.Analyze(narrow, GradingAxis.Z, 2, 6, .35, CancellationToken.None);
        Require(r.LowerDiameterMm <= .03000001 && r.UpperDiameterMm >= .03 && r.Classify(.02) != ClearanceStatus.Fail,
                "Thin material reported a false pass or false failure.");
        var neck = Neck();
        CheckUpperSeparator(neck, .30, "square neck");
        // Each closed material bar reaches both planes. Their bottlenecks are at
        // different heights, and the optimum is the wider of the two true paths.
        CheckUpperSeparator(Join(Neck(.15, -2.37, 3.3), Neck(.23, 2.52, 4.8)), .46, "two parallel routes");
        r = MorphClearance.Analyze(neck, GradingAxis.Z, 2, 6, .085, CancellationToken.None);
        Require(r.LowerDiameterMm <= .300001 && r.UpperDiameterMm >= .299999 &&
                    r.Classify(.27) == ClearanceStatus.Pass && r.Classify(.55) == ClearanceStatus.Fail,
                "The passage must cross the 0.30 mm neck inside the wider material.");
        Require(r.Classify((r.LowerDiameterMm + r.UpperDiameterMm) / 2) == ClearanceStatus.Uncertain,
                "The unresolved diameter interval must stay uncertain.");
        r = MorphClearance.Analyze(neck, GradingAxis.Z, 2, 6, .6, CancellationToken.None);
        Require(r.Classify(.29) != ClearanceStatus.Fail && r.LowerDiameterMm <= .300001,
                "A coarse grid lost a physically passable thin connection.");
        bool cancelled = false;
        try
        {
            MorphClearance.Analyze(box, GradingAxis.Z, 2, 6, .1, new CancellationToken(true));
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        Require(cancelled, "Cancelled clearance analysis still ran.");
    }
}
