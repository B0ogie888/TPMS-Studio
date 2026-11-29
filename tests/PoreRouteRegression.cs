using System;
using System.Collections.Generic;
using System.Threading;
using TpmsStudio;

internal static class PoreRouteRegression
{
    static readonly Spec Box = new Spec { XMin = -2, XMax = 2, YMin = -2, YMax = 2, ZMin = -4, ZMax = 4 };
    static readonly CancellationToken Token = CancellationToken.None;

    static MeshData Block(double x0, double x1, double y0, double y1, double z0, double z1)
    {
        var v = new V3[8];
        for (int i = 0; i < v.Length; i++)
            v[i] = new V3((i & 1) == 0 ? x0 : x1, (i & 2) == 0 ? y0 : y1, (i & 4) == 0 ? z0 : z1);
        return new MeshData { Vertices = v, Indices = new[] { 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6, 0, 1, 5, 0, 5, 4, 2,
                                                              6, 7, 2, 7, 3, 0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5 } };
    }

    // A square through-pore of known half-width. Restricting its central section
    // introduces a bottleneck; all of the outer face touches the source box.
    static MeshData Channel(double throat)
    {
        var v = new List<V3>();
        var f = new List<int>();
        foreach (double z in new[] { -4.0, -1.0, -.5, .5, 1.0, 4.0 })
            foreach (double r in new[] { 2.0, Math.Abs(z) <= .5 ? throat : 1.0 })
                v.AddRange(new[] { new V3(-r, -r, z), new V3(r, -r, z), new V3(r, r, z), new V3(-r, r, z) });
        for (int j = 0; j < 4; j++)
        {
            int k = (j + 1) % 4;
            for (int layer = 0; layer < 5; layer++)
            {
                int i = 8 * layer;
                Quad(f, i + j, i + k, i + k + 8, i + j + 8);
                Quad(f, i + j + 4, i + j + 12, i + k + 12, i + k + 4);
            }
            Quad(f, j, j + 4, k + 4, k);
            Quad(f, 40 + j, 40 + k, 44 + k, 44 + j);
        }
        return new MeshData { Vertices = v.ToArray(), Indices = f.ToArray() };
    }

    static void Quad(List<int> f, int a, int b, int c, int d)
    {
        f.AddRange(new[] { a, b, c, a, c, d });
    }

    static void Need(bool condition, string why)
    {
        if (!condition) throw new Exception("Pore route: " + why);
    }

    static void CheckChannel(double radius)
    {
        MeshData m = Channel(radius);
        var a = new PorePort(GradingAxis.Z, -2);
        var b = new PorePort(GradingAxis.Z, 2);
        double pass = 2 * radius - .025, fail = 2 * radius + .1;
        var r = PoreRoute.CheckDiameter(m, Box, null, a, b, pass, null, Token);
        Need(r.Classify(pass) == ClearanceStatus.Pass && r.Path.Length >= 2, "missing continuous channel");
        Need(r.LowerDiameterMm <= 2 * radius + 1e-9 && r.UpperDiameterMm >= 2 * radius - 1e-9, "invalid bracket");
        foreach (var p in r.Path)
            Need(p.Z >= -2 && p.Z <= 2 && Math.Abs(p.X) < 1 && Math.Abs(p.Y) < 1, "left the pore");
        var denied = PoreRoute.CheckDiameter(m, Box, null, a, b, fail, r, Token);
        Need(denied.Classify(fail) == ClearanceStatus.Fail && denied.LowerDiameterMm >= r.LowerDiameterMm,
             "known throat too narrow or cached witness lost");
    }

    internal static void Run()
    {
        CheckPair();
        CheckChannel(1);
        CheckChannel(.6);
        var floor = new PorePort(GradingAxis.Z, -2);
        var ceiling = new PorePort(GradingAxis.Z, 2);
        var plug = Block(-2, 2, -2, 2, -.4, .4);
        var host = Plate.FromMesh(Block(-2, 2, -2, 2, -4, 4));
        var blocked = PoreRoute.CheckDiameter(plug, Box, host, floor, ceiling, .5, null, Token);
        Need(blocked.Classify(.5) == ClearanceStatus.Fail && blocked.Path.Length == 0,
             "escaped around a closed plug");

        var divider = Block(-.1, .1, -2, 2, -4, 4);
        var start = new PorePort(GradingAxis.Z, new V3(1, 0, 2), .22);
        var finish = new PorePort(GradingAxis.Z, new V3(-1, 0, -2), .22);
        var separate = PoreRoute.CheckDiameter(divider, Box, null, start, finish, .7, null, Token);
        Need(separate.Classify(.7) == ClearanceStatus.Fail, "ignored local disks across solid partition");
        // Different axes and reversed Z direction: endpoints must stay inside the
        // exact selected disks while the path has freedom between the sections.
        var side = new PorePort(GradingAxis.Y, new V3(1, .4, -2), .22);
        var through = PoreRoute.CheckDiameter(divider, Box, null, start, side, .7, separate, Token);
        Need(through.Classify(.7) == ClearanceStatus.Pass, "perpendicular local portals");
        var first = through.Path[0];
        var last = through.Path[through.Path.Length - 1];
        Need(first.Z == 2 && last.Y == .4 && start.Covers(first, 0) && side.Covers(last, 0), "missed local portals");
        var wrong = new PorePort(GradingAxis.Z, new V3(0, 0, 2), .02);
        Need(PoreRoute.CheckDiameter(divider, Box, null, wrong, side, .1, through, Token).Classify(.1) ==
                 ClearanceStatus.Fail,
             "selected disk lies inside an obstacle");
        var samePlane = new PorePort(GradingAxis.Z, new V3(1, 1, 2), .22);
        var lateral = PoreRoute.CheckDiameter(divider, Box, null, start, samePlane, .7, through, Token);
        Need(lateral.Classify(.7) == ClearanceStatus.Pass && start.Covers(lateral.Path[0], 0) &&
                 samePlane.Covers(lateral.Path[lateral.Path.Length - 1], 0),
             "two separate regions on the same slice");
        Console.WriteLine("Pore routes: analytic through channel and constriction, blocked plug, local and " +
                          "perpendicular ports passed.");
    }

    static void CheckPair()
    {
        var host = Plate.FromMesh(Block(-2, 2, -2, 2, -4, 4));
        var wide = new FamilyComparisonSample(SurfaceKind.Gyroid,new PorosityResult(Channel(1),1,0,70),Token);
        var narrow = new FamilyComparisonSample(SurfaceKind.SchwarzP,new PorosityResult(Channel(.6),1,0,70),Token);
        var models = new FamilyComparisonResult(wide,narrow,70,Box,host);
        var input = new PorePort(GradingAxis.Z,-2);
        var output = new PorePort(GradingAxis.Z,2);
        var pair = FamilyComparisonPores.Check(models,input,output,1.5,Token);
        Need(pair.First.Classify(1.5) == ClearanceStatus.Pass && pair.Second.Classify(1.5) == ClearanceStatus.Fail,
             "paired channels must give opposite verdicts");
        Need(pair.First.LowerDiameterMm <= 2 && pair.First.UpperDiameterMm >= 2 &&
             pair.Second.LowerDiameterMm <= 1.2 && pair.Second.UpperDiameterMm >= 1.2,
             "pair bounds exclude the exact analytic diameter");
        Need(pair.First.Path.Length >= 2 && pair.First.Path[0].Z == -2 && pair.First.Path[pair.First.Path.Length-1].Z == 2,
             "endpoints left the shared sections");
        Need(pair.First.Space == null && pair.Second.Space == null,"pair retains the two distance trees");
        var known = FamilyComparisonPores.Check(models,input,output,1.5,Token,pair);
        Need(known.First == pair.First && known.Second == pair.Second,"known pair was recomputed");

        var insideWall = new PorePort(GradingAxis.Z,new V3(1.6,1.6,-2),.05);
        var blocked = FamilyComparisonPores.Check(models,insideWall,output,.2,Token,pair);
        Need(blocked.First.Classify(.2) == ClearanceStatus.Fail && blocked.Second.Classify(.2) == ClearanceStatus.Fail,
             "failed to invalidate both witnesses when the input disk changed");
        using (var stop = new CancellationTokenSource())
        {
            bool cancelled = false;
            try { FamilyComparisonPores.Check(models,input,output,1.5,stop.Token,pair,kind => {
                if (kind == narrow.Kind) stop.Cancel();
            }); }
            catch (OperationCanceledException) { cancelled = true; }
            Need(cancelled,"partial cancelled results were published");
        }
        Console.WriteLine("Paired pore paths: 2.0/1.2 mm analytic channels, shared sections, reselected local disk and cancellation passed.");
    }
}
