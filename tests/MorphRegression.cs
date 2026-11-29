using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class MorphRegression
{
    private static HashSet<Tuple<float,float,float>> InteriorVertices(MeshData mesh, GradingAxis axis, double start, double end)
    {
        var points = new HashSet<Tuple<float,float,float>>();
        foreach (V3 p in mesh.Vertices)
            if (GradedProfile.Coordinate(p,axis) > start && GradedProfile.Coordinate(p,axis) < end)
                points.Add(Tuple.Create((float)p.X,(float)p.Y,(float)p.Z));
        return points;
    }

    private static void CheckPureEnd(MeshData morph, Spec spec, SurfaceKind kind, GradingAxis axis, double wall, bool beginning)
    {
        var piece = spec.WithThickness(wall);
        piece.Kind = kind;
        // Use the complete bounding box for the control too: the engine bases its
        // STL precision margin on the extremal coordinates of the whole mesh.
        double origin = beginning ? GradedProfile.Coordinate(new V3(spec.XMin,spec.YMin,spec.ZMin),axis)
                                  : GradedProfile.Coordinate(new V3(spec.XMax,spec.YMax,spec.ZMax),axis)-spec.Period;
        double start = origin + spec.Period/spec.Samples, end = origin + spec.Period - spec.Period/spec.Samples;
        var expected = InteriorVertices(Geometry.Build(piece,CancellationToken.None),axis,start,end);
        var actual = InteriorVertices(morph,axis,start,end);
        int count = actual.Count;
        actual.IntersectWith(expected);
        // Sign choice and floating-point tie breaking may move occasional vertices by one STL ULP.
        if (actual.Count < .995*Math.Max(expected.Count,count) || expected.Count == 0)
            throw new InvalidDataException("The pure plateau does not reproduce the " + kind + " surface.");
    }

    private static int Check(Spec spec, Plate shape, string originalPath, MorphProfile p, string path, bool coupon,
                             Action<MorphResult> checkResult = null)
    {
        var result = p.FromKind == SurfaceKind.Gyroid && p.ToKind == SurfaceKind.Diamond
            ? MorphGyroidDiamond.Build(spec,shape,p,CancellationToken.None)
            : MorphStructures.Build(spec,shape,p,CancellationToken.None);
        double total = StlRegression.VerifyExport(result.Mesh, spec, path, coupon);
        double start = p.Axis == GradingAxis.X ? spec.XMin : p.Axis == GradingAxis.Y ? spec.YMin : spec.ZMin;
        double end = p.Axis == GradingAxis.X ? spec.XMax : p.Axis == GradingAxis.Y ? spec.YMax : spec.ZMax;
        double volume = Porosity.RegionVolumeMm3(spec,shape);
        GradedRegression.Near(result.Percent,100*(1-total/volume),.00002,"Total morph porosity");
        var lo = new List<double> { start, p.Center + p.Width/2, p.Center - p.Width/2 };
        var hi = new List<double> { p.Center - p.Width/2, end, p.Center + p.Width/2 };
        for (int third = 0; third < 3; third++)
        {
            lo.Add(p.Center-p.Width/2 + third*p.Width/3);
            hi.Add(p.Center-p.Width/2 + (third+1)*p.Width/3);
        }
        foreach (double x in result.ProfilePositionMm)
        {
            lo.Add(x-spec.Period/2);
            hi.Add(x+spec.Period/2);
        }
        var material = GradedRegression.ReadSlabs(path,p.Axis,lo,hi);
        var original = shape == null ? null : GradedRegression.ReadSlabs(originalPath,p.Axis,lo,hi);
        double minWindow = 100, maxWindow = 0, worstBandWindow = 0;
        var measured = new double[material.Length];
        for (int i=0; i<material.Length; i++)
        {
            double region = shape == null ? (hi[i]-lo[i])*volume/(end-start) : original[i];
            measured[i] = 100*(1-material[i]/region);
            if (i < 2)
            {
                GradedRegression.Near(result.PlateauPercent[i],measured[i],.00002,"Morph plateau report");
                GradedRegression.Near(result.PlateauVolumeMm3[i],region,.00002,"Morph plateau region");
                GradedRegression.Near(result.PlateauMaterialMm3[i],material[i],.00002,"Morph plateau material");
                GradedRegression.Near(measured[i],p.TargetPercent,1.00001,"Morph plateau target");
            }
            else if (i == 2)
            {
                GradedRegression.Near(result.TransitionPercent,measured[i],.00002,"Transition report");
                GradedRegression.Near(measured[i],p.TargetPercent,1.00001,"Transition target");
            }
            else if (i < 6)
            {
                GradedRegression.Near(result.TransitionThirdsPercent[i-3],measured[i],.00002,"Transition third report");
                GradedRegression.Near(measured[i],p.TargetPercent,3.00001,"Transition third target");
            }
            else
            {
                GradedRegression.Near(result.ProfilePercent[i-6],measured[i],.00002,"Morph sliding window");
                minWindow = Math.Min(minWindow,measured[i]);
                maxWindow = Math.Max(maxWindow,measured[i]);
                if (Math.Abs(result.ProfilePositionMm[i-6] - p.Center) <= p.Width/2)
                    worstBandWindow = Math.Max(worstBandWindow,Math.Abs(measured[i]-p.TargetPercent));
            }
        }
        GradedRegression.Near(result.MaxTransitionWindowError,worstBandWindow,.00002,"Maximum transition window error");
        GradedRegression.Near(worstBandWindow,0,2.00001,"Transition window target");
        if (!p.UsesLegacyBlend)
        {
            double first = Math.Max(start+spec.Period/2,p.Center-p.Width/2);
            double last = Math.Min(end-spec.Period/2,p.Center+p.Width/2);
            double previous = first;
            foreach (double center in result.ProfilePositionMm)
            {
                if (center < first || center > last) continue;
                if (center-previous > spec.Period/32+1e-10)
                    throw new InvalidDataException("Missing window inside the transition.");
                previous = center;
            }
            if (last-previous > 1e-10) throw new InvalidDataException("The last transition window was skipped.");
        }
        if (result.BridgingComponents < 1) throw new InvalidDataException("Missing material connection across the transition.");
        if (result.MaterialBodiesBefore < 1 || result.MaterialBodiesAfter < 1 ||
            (p.ConnectedOnly && result.MaterialBodiesAfter != 1) ||
            (!p.ConnectedOnly && (result.MaterialBodiesBefore != result.MaterialBodiesAfter || result.RemovedVolumeMm3 != 0)))
            throw new InvalidDataException("Inconsistent physical body count for the requested morph mode.");
        if (result.RemovedBodies == null || result.RemovedBodies.Length != result.MaterialBodiesBefore-result.MaterialBodiesAfter)
            throw new InvalidDataException("Missing geometry of discarded physical bodies.");
        CheckBodyDetails(result.RemovedBodies,result.RemovedVolumeMm3);
        if (checkResult != null) checkResult(result);
        if (shape == null)
        {
            CheckPureEnd(result.Mesh,spec,p.FromKind,p.Axis,result.ThicknessMm[0],true);
            CheckPureEnd(result.Mesh,spec,p.ToKind,p.Axis,result.ThicknessMm[1],false);
        }
        if (coupon)
        {
            GradedRegression.Near(minWindow,p.TargetPercent,2.00001,"Minimum window porosity");
            GradedRegression.Near(maxWindow,p.TargetPercent,2.00001,"Maximum window porosity");
            int paths = StlPorePaths.Count(path,spec,.2,.2);
            if (paths < 2) throw new InvalidDataException("Could not trace both pore networks through the exported coupon.");
            Console.WriteLine("Morph coupon P={0}, N={1}, width={2}: {3} through components at 0.2 mm clearance.",
                spec.Period,spec.Samples,p.Width,paths);
        }
        Console.WriteLine("Morph {0} -> {1}, {2}: plateaus {3:F3}/{4:F3}, transition {5:F3}, windows {6:F3}..{7:F3} %.",
            p.FromKind,p.ToKind,p.Axis,measured[0],measured[1],measured[2],minWindow,maxWindow);
        if (result.DiamondSign != result.ToFieldSign)
            throw new InvalidDataException("Legacy field orientation differs from the selected registration.");
        return result.ToFieldSign;
    }

    static void CheckMeanSquare(SurfaceKind kind)
    {
        const int n = 8;
        double sum = 0;
        for (int x = 0; x < n; x++)
        for (int y = 0; y < n; y++)
        for (int z = 0; z < n; z++)
        {
            double a = x*2*Math.PI/n, b = y*2*Math.PI/n, c = z*2*Math.PI/n;
            V3 gradient;
            double f = Geometry.EvaluateField(kind,Math.Sin(a),Math.Sin(b),Math.Sin(c),
                                              Math.Cos(a),Math.Cos(b),Math.Cos(c),out gradient);
            sum += f*f;
        }
        GradedRegression.Near(sum/(n*n*n),MorphField.MeanSquare(kind),1e-12,"Periodic mean square for " + kind);
    }

    static double WallLevel(MorphField field, V3 point, double k)
    {
        double x = k*point.X, y = k*point.Y, z = k*point.Z;
        return field.Distance(point,Math.Sin(x),Math.Sin(y),Math.Sin(z),Math.Cos(x),Math.Cos(y),Math.Cos(z))
               - .5*field.WallAt(point);
    }

    static void CheckSmoothJoins(Spec spec, MorphProfile p)
    {
        var field = new MorphField(spec,p,-1,new[]{.5,.9,.7,.8,.6});
        double h = spec.Period*1e-5, k = 2*Math.PI/spec.Period;
        foreach (double x in new[]{p.Center-p.Width/2,p.Center+p.Width/2})
        foreach (double y in new[]{.37,1.83,2.71})
        {
            // Second-order one-sided derivatives use different sides of the actual wall
            // field. This includes the derivative of its gradient normalization.
            Func<double,double> value = u => WallLevel(field,new V3(u,y,2.17),k);
            double left = (3*value(x)-4*value(x-h)+value(x-2*h))/(2*h);
            double right = (-3*value(x)+4*value(x+h)-value(x+2*h))/(2*h);
            GradedRegression.Near(left,right,2e-6,"Wall tangent on the plateau junction " + p.FromKind + " -> " + p.ToKind);
        }
    }

    static void Reject(Action build,string message)
    {
        try { build(); }
        catch (ArgumentException e) { if (e.Message.Contains(message)) return; throw; }
        throw new InvalidDataException("Expected morph validation: " + message);
    }

    static void CheckDirectedPairs(string path)
    {
        var spec = new Spec {XMax=40,YMax=8,ZMin=2,ZMax=10,Period=8,Thickness=1,Samples=16};
        var p = new MorphProfile {Axis=GradingAxis.X,Center=20,Width=8,TargetPercent=70};
        var families = (SurfaceKind[])Enum.GetValues(typeof(SurfaceKind));
        foreach (SurfaceKind from in families)
        {
            CheckMeanSquare(from);
            spec.Kind = p.FromKind = from;
            foreach (SurfaceKind to in families)
            {
                if (to == from) continue;
                p.ToKind = to;
                if (from != SurfaceKind.Gyroid || to != SurfaceKind.Diamond) CheckSmoothJoins(spec,p);
                bool throughPores = (from == SurfaceKind.SchwarzP && to == SurfaceKind.Diamond) ||
                                    (from == SurfaceKind.Diamond && to == SurfaceKind.SchwarzP);
                Check(spec,null,null,p,path,throughPores);
            }
        }
        spec.Kind = p.FromKind = SurfaceKind.IWP;
        p.ToKind = p.FromKind;
        Reject(() => p.Validate(spec),"должны различаться");
        p.ToKind = (SurfaceKind)101;
        Reject(() => p.Validate(spec),"из каталога");
        p.ToKind = SurfaceKind.Neovius;
        p.FromKind = (SurfaceKind)(-1);
        Reject(() => p.Validate(spec),"из каталога");
        p.FromKind = SurfaceKind.FRD;
        Reject(() => p.Validate(spec),"начальным семейством");
        p.FromKind = spec.Kind;
        p.Width = 16;
        // The preferred registration misses the material connection. The opposite
        // registration exceeds the dense sliding-window tolerance.
        Reject(() => MorphStructures.Build(spec,null,p,CancellationToken.None),"не соединяет");
        p.Width = 8;
        var rotated = new Spec {XMin=2,XMax=10,YMax=40,ZMax=8,Period=8,Thickness=1,Samples=16};
        p.Axis = GradingAxis.Y;
        rotated.Kind = p.FromKind = SurfaceKind.SchwarzP;
        p.ToKind = SurfaceKind.IWP;
        Check(rotated,null,null,p,path,false);
        rotated.XMin = 0; rotated.XMax = 8; rotated.YMin = 2; rotated.YMax = 10; rotated.ZMax = 40;
        p.Axis = GradingAxis.Z;
        rotated.Kind = p.FromKind = SurfaceKind.FRD;
        p.ToKind = SurfaceKind.FischerKochS;
        Check(rotated,null,null,p,path,false);
    }

    static MeshData Box(double x0,double x1,double y0,double y1,double z0,double z1)
    {
        var points = new V3[8];
        for (int i = 0; i < points.Length; i++)
            points[i] = new V3((i&1)==0 ? x0 : x1,(i&2)==0 ? y0 : y1,(i&4)==0 ? z0 : z1);
        return new MeshData {Vertices=points,Indices=new[]{
            0,2,3, 0,3,1, 4,5,7, 4,7,6, 0,1,5, 0,5,4,
            2,6,7, 2,7,3, 0,4,6, 0,6,2, 1,3,7, 1,7,5 }};
    }

    static Plate Shells(params MeshData[] shells)
    {
        // Import independently computes outer and cavity orientation from the geometry.
        return Plate.FromMesh(Join(shells));
    }

    static MeshData Join(params MeshData[] shells)
    {
        var vertices = new List<V3>();
        var indices = new List<int>();
        foreach (var shell in shells)
        {
            int offset = vertices.Count;
            vertices.AddRange(shell.Vertices);
            foreach (int i in shell.Indices) indices.Add(offset+i);
        }
        return new MeshData {Vertices=vertices.ToArray(),Indices=indices.ToArray()};
    }

    static void CheckBodyDetails(MorphRemovedBody[] parts,double expectedVolume)
    {
        double sum = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Id != i+1 || !(part.VolumeMm3 > 0) || (i > 0 && part.VolumeMm3 > parts[i-1].VolumeMm3) ||
                part.TriangleCount == 0 || part.TriangleCount != part.Mesh.Indices.Length/3)
                throw new InvalidDataException("Invalid diagnostic island rank, volume or triangle count.");
            var domain = Plate.FromMesh(part.Mesh);
            GradedRegression.Near(domain.VolumeMm3,part.VolumeMm3,Math.Max(1e-12,part.VolumeMm3*1e-10),"Physical volume of classified island");
            if (!part.Minimum.Equals(new V3(domain.XMin,domain.YMin,domain.ZMin)) ||
                !part.Maximum.Equals(new V3(domain.XMax,domain.YMax,domain.ZMax)))
                throw new InvalidDataException("Island bounds do not enclose exactly its own triangles.");
            sum += part.VolumeMm3;
        }
        GradedRegression.Near(sum,expectedVolume,Math.Max(1e-12,expectedVolume*1e-12),"Sum of excluded volumes");
    }

    // Compare oriented triangles by their exact coordinates, independent of vertex indexing
    // or the choice of a triangle's first corner. No face may be missing or assigned twice.
    static void CheckPartition(MeshData before,MeshData retained,MorphRemovedBody[] removed)
    {
        var vertexIds = new Dictionary<Tuple<double,double,double>,int>();
        var faces = new HashSet<Tuple<int,int,int>>();
        Action<MeshData,bool> visit = (mesh,add) => {
            var ids = new int[mesh.Vertices.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                V3 p = mesh.Vertices[i];
                var key = Tuple.Create(p.X,p.Y,p.Z);
                if (!vertexIds.TryGetValue(key,out ids[i]))
                {
                    if (!add) throw new InvalidDataException("Island has a vertex outside the accepted trial geometry.");
                    ids[i] = vertexIds.Count;
                    vertexIds.Add(key,ids[i]);
                }
            }
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                int a = ids[mesh.Indices[i]], b = ids[mesh.Indices[i+1]], c = ids[mesh.Indices[i+2]];
                var triangle = a < b && a < c ? Tuple.Create(a,b,c) : b < c ? Tuple.Create(b,c,a) : Tuple.Create(c,a,b);
                if (!(add ? faces.Add(triangle) : faces.Remove(triangle)))
                    throw new InvalidDataException("An oriented triangle was repeated, reversed or moved.");
            }
        };
        visit(before,true);
        visit(retained,false);
        foreach (var body in removed) visit(body.Mesh,false);
        if (faces.Count != 0) throw new InvalidDataException("Triangles were lost from the partition.");
    }

    static void CheckDiagnosticPartition()
    {
        var retained = Box(0,10,0,8,0,8);
        var hollow = Box(12,18,0,6,0,6);
        var voidShell = Box(13,17,1,5,1,5);
        var nested = Box(14,16,2,4,2,4);
        var twin = Box(20,22,0,2,0,2);
        var domain = Shells(twin,nested,voidShell,retained,hollow);
        var mesh = domain.BoundaryMesh;
        var partition = MorphBodies.Analyze(mesh,GradingAxis.X,2,7,true,CancellationToken.None,true);
        var removed = partition.DescribeRemoved(CancellationToken.None);
        CheckBodyDetails(removed,152+8+8);
        CheckPartition(mesh,partition.Mesh,removed);
        if (removed.Length != 3 || removed[0].VolumeMm3 != 152 || removed[0].TriangleCount != 24 ||
            removed[1].Minimum.X != 14 || removed[2].Minimum.X != 20 || removed[1].VolumeMm3 != 8)
            throw new InvalidDataException("Nested islands, cavities or equal-volume ranks are wrong.");
        // Permute triangle order and rotate each triangle, preserving its orientation.
        var permuted = new MeshData {Vertices=mesh.Vertices,Indices=new int[mesh.Indices.Length]};
        for (int f=0; f<mesh.Indices.Length; f+=3)
            for (int j=0; j<3; j++) permuted.Indices[f+j] = mesh.Indices[mesh.Indices.Length-f-3+(j+1)%3];
        var shuffled = MorphBodies.Analyze(permuted,GradingAxis.X,2,7,true,CancellationToken.None,true)
                                  .DescribeRemoved(CancellationToken.None);
        for (int i=0; i<removed.Length; i++)
            if (!removed[i].Minimum.Equals(shuffled[i].Minimum) || removed[i].VolumeMm3 != shuffled[i].VolumeMm3 ||
                removed[i].Id != shuffled[i].Id) throw new InvalidDataException("Island IDs depend on triangle numbering.");
        var otherBridge = Box(0,10,20,28,0,8);
        foreach (var candidate in new[]{Join(otherBridge,retained),Join(retained,otherBridge)})
        {
            var equalBridges = MorphBodies.Analyze(candidate,GradingAxis.X,2,7,true,CancellationToken.None,true);
            var excluded = equalBridges.DescribeRemoved(CancellationToken.None);
            if (excluded.Length != 1 || excluded[0].Minimum.Y != 20)
                throw new InvalidDataException("Equivalent bridging solids changed places when the source order changed.");
        }

        // Fold a tiny top-face triangle across the neighbouring diagonal of the principal
        // body. The production repair must actually contract an edge and replace its buffers.
        var points = new List<V3>(retained.Vertices);
        points.Add(new V3(1e-7,2e-7,8));
        var indices = new List<int>(retained.Indices);
        indices[8] = 8;
        indices.AddRange(new[]{5,7,8,7,4,8});
        var folded = new MeshData {Vertices=points.ToArray(),Indices=indices.ToArray()};
        var full = Join(folded,twin);
        full.PendingSolidCheck = true;
        var first = MorphBodies.Analyze(full,GradingAxis.X,2,7,true,CancellationToken.None,true);
        if (!Geometry.PrepareSolidOutput(first.Mesh,CancellationToken.None) || first.Mesh.Indices.Length != 36)
            throw new InvalidDataException("The retained-body repair fixture did not replace the folded surface.");
        var final = MorphBodies.Analyze(first.Mesh,GradingAxis.X,2,7,true,CancellationToken.None,true);
        final.IncludeEarlierSelection(first);
        CheckPartition(Join(first.Mesh,twin),final.Mesh,final.DescribeRemoved(CancellationToken.None));

        // In the initial fit any repair precedes selection, including repairs to an
        // excluded body's triangles. The diagnostic must show that repaired geometry.
        full = Join(folded,Box(-2,12,14,22,0,8));
        full.PendingSolidCheck = true;
        if (!Geometry.PrepareSolidOutput(full,CancellationToken.None)) throw new InvalidDataException("Full fit was not repaired.");
        final = MorphBodies.Analyze(full,GradingAxis.X,2,7,true,CancellationToken.None,true);
        var repairedBodies = final.DescribeRemoved(CancellationToken.None);
        if (repairedBodies.Length != 1 || repairedBodies[0].TriangleCount != 12)
            throw new InvalidDataException("Island contains geometry from before the final mesh repair.");
        CheckPartition(full,final.Mesh,repairedBodies);
    }

    static void CheckNestedBodies()
    {
        var outside = Box(0,10,0,10,0,10);
        var cavity = Box(1,9,1,9,1,9);
        var island = Box(2,8,2,8,2,8);
        var innerCavity = Box(3,7,3,7,3,7);
        var remote = Box(16,36,0,10,0,10);
        var source = Shells(innerCavity,remote,cavity,island,outside);
        var all = MorphBodies.Analyze(source.BoundaryMesh,GradingAxis.X,3,7,false,CancellationToken.None);
        if (all.Before != 3 || all.After != 3 || all.Boundaries != 5 || all.RemovedVolume != 0)
            throw new InvalidDataException("Cavities were counted as separate bodies in the ordinary mode.");
        var selected = MorphBodies.Analyze(source.BoundaryMesh,GradingAxis.X,3,7,true,CancellationToken.None);
        if (selected.Before != 3 || selected.After != 1 || selected.Boundaries != 2)
            throw new InvalidDataException("An island nested inside a cavity was joined to its enclosing body.");
        GradedRegression.Near(selected.RemovedVolume,2000+216-64,1e-8,"Nested and remote material removed");
        var retained = Plate.FromMesh(selected.Mesh);
        GradedRegression.Near(retained.VolumeMm3,1000-512,1e-8,"Exterior with its original cavity");
        if (retained.Solid.Contains(new V3(2.5,5,5)) || !retained.Solid.Contains(new V3(.5,5,5)))
            throw new InvalidDataException("The selected hollow body has the wrong occupied region.");
        // Its exterior encloses 1000, but it contains only 488 of material.
        // This solid 560-volume bridge must win, while the remote 2000-volume box cannot.
        source = Shells(outside,island,Box(0,10,12,19,1,9),remote,innerCavity,cavity);
        selected = MorphBodies.Analyze(source.BoundaryMesh,GradingAxis.X,3,7,true,CancellationToken.None);
        if (selected.Before != 4 || selected.Boundaries != 1) throw new InvalidDataException("Wrong winning bridge.");
        GradedRegression.Near(Plate.FromMesh(selected.Mesh).VolumeMm3,560,1e-8,"Select by net material volume");
        GradedRegression.Near(selected.RemovedVolume,2640,1e-8,"Volume of discarded hollow bodies");
        source = Shells(Box(3,10,20,40,0,10),Box(0,10,0,2,0,2));
        selected = MorphBodies.Analyze(source.BoundaryMesh,GradingAxis.X,3,7,true,CancellationToken.None);
        GradedRegression.Near(Plate.FromMesh(selected.Mesh).VolumeMm3,40,1e-8,"A tangential body cannot win");
        selected = MorphBodies.Analyze(Box(3,7,0,4,0,4),GradingAxis.X,3,7,true,CancellationToken.None);
        if (selected.Bridges != 0) throw new InvalidDataException("Touching the two planes did not enter either plateau.");
    }

    static void CheckRetainedFit(string exportPath)
    {
        var source = Shells(Box(0,40,0,8,0,8),Box(0,40,16,20,0,8));
        var spec = new Spec {Kind=SurfaceKind.Gyroid,XMax=40,YMax=20,ZMax=8,Period=8,Thickness=1,Samples=12};
        var profile = new MorphProfile {FromKind=spec.Kind,ToKind=SurfaceKind.Diamond,
            Axis=GradingAxis.X,Center=20,Width=8,TargetPercent=70};
        var full = MorphStructures.Build(spec,source,profile,CancellationToken.None);
        var unadjusted = MorphBodies.Analyze(full.Mesh,profile.Axis,16,24,true,CancellationToken.None);
        double unadjustedPercent = 100*(1-Porosity.MeshVolumeMm3(unadjusted.Mesh,CancellationToken.None)/source.VolumeMm3);
        if (unadjustedPercent < 75) throw new InvalidDataException("Fixture no longer exercises fitting after selection.");
        string original = Path.Combine(Path.GetDirectoryName(exportPath),"two-bodies-"+Guid.NewGuid().ToString("N")+".stl");
        try
        {
            Geometry.WriteStl(source.BoundaryMesh,original);
            profile.ConnectedOnly = true;
            Check(spec,source,original,profile,exportPath,false, r =>
            {
                if (!(r.RemovedVolumeMm3 > 0) || r.MaterialBodiesBefore < 2)
                    throw new InvalidDataException("The detached material was not excluded before calibration.");
                bool exportable;
                var field = new MorphField(spec,profile,r.ToFieldSign,r.ControlThicknessMm);
                var raw = Geometry.BuildCore(spec.WithThickness(r.ThicknessMm[0]),source,CancellationToken.None,true,out exportable,null,field);
                if (!exportable) throw new InvalidDataException("Could not reconstruct the accepted fit.");
                Geometry.PrepareSolidOutput(raw,CancellationToken.None);
                CheckPartition(raw,r.Mesh,r.RemovedBodies);
                if (Math.Abs(r.RemovedVolumeMm3-unadjusted.RemovedVolume) < 1)
                    throw new InvalidDataException("Fixture no longer distinguishes first and accepted excluded material.");
            });
        }
        finally { if (File.Exists(original)) File.Delete(original); }
    }

    public static void Run(string path, string sleevePath)
    {
        CheckDiagnosticPartition();
        CheckNestedBodies();
        CheckRetainedFit(path);
        CheckDirectedPairs(path);
        var spec = new Spec { Kind=SurfaceKind.Gyroid, XMax=64, YMax=8, ZMin=2, ZMax=10, Period=8, Thickness=1, Samples=16 };
        var p = new MorphProfile { Axis=GradingAxis.X, Center=32, Width=16, TargetPercent=70 };
        int mediumSign = Check(spec,null,null,p,path,true);
        spec.Samples = 24;
        if (mediumSign != Check(spec,null,null,p,path,true)) throw new InvalidDataException("Phase registration changed under refinement.");
        p.Width = 8;
        Check(spec,null,null,p,path,true);
        // At this centre the original equal-weight mix has opposing gradients
        // at pi,pi,pi. The alternative sign preserves the same two end sheets.
        p.Center = 36;
        spec.Samples = 16;
        int shiftedSign = Check(spec,null,null,p,path,true);
        if (shiftedSign == mediumSign) throw new InvalidDataException("The documented singular registration was not avoided.");
        var sleeve = Plate.ReadStl(sleevePath);
        var solid = new Spec { Kind=SurfaceKind.Gyroid, XMin=sleeve.XMin, XMax=sleeve.XMax,
            YMin=sleeve.YMin,YMax=sleeve.YMax,ZMin=sleeve.ZMin,ZMax=sleeve.ZMax,Period=8,Thickness=1,Samples=16 };
        foreach (var axis in new[] {GradingAxis.Y, GradingAxis.Z})
        {
            double start = axis == GradingAxis.Y ? solid.YMin : solid.ZMin;
            double end = axis == GradingAxis.Y ? solid.YMax : solid.ZMax;
            var along = new MorphProfile {Axis=axis,Center=(start+end)/2,Width=(end-start)/2,TargetPercent=70};
            Check(solid,sleeve,sleevePath,along,path,false);
        }
        // Rebuild the portable high-detail example in the original lattice, then
        // compare its reopened binary STL to the independent source file.
        string examples = Path.GetDirectoryName(sleevePath);
        string sourcePath = Path.Combine(examples,"gyroid-surface-depth.stl");
        var example = ProjectFile.Read(Path.Combine(examples,"iwp-fischer-koch-s-sleeve.tpms.json"));
        var exampleSpec = example.ToSpec();
        var source = Plate.ReadStl(sourcePath);
        var pair = example.RestoreMorph();
        if (source.FaceCount != 224740 || exampleSpec.Samples != 24 || pair.FromKind != SurfaceKind.IWP ||
            pair.ToKind != SurfaceKind.FischerKochS)
            throw new InvalidDataException("Unexpected family pair, detail or domain in the lattice sleeve example.");
        pair.ConnectedOnly = true;
        Check(exampleSpec,example.RestorePlate(),sourcePath,pair,path,false, r =>
        {
            if (r.MaterialBodiesBefore != 21 || r.MaterialBodiesAfter != 1)
                throw new InvalidDataException("The lattice sleeve must retain its complete principal body.");
            GradedRegression.Near(r.RemovedVolumeMm3,.2975249941,.00001,"Detached lattice-sleeve volume");
            GradedRegression.Near(r.MaterialCm3*1000,303.884204,.0001,"Whole connected lattice sleeve");
        });
        var reopened = Plate.ReadStl(path);
        if (reopened.Solid.ShellEulerNumbers(CancellationToken.None).Length != 1)
            throw new InvalidDataException("Detached boundaries in the reopened connected sleeve.");
        StlContainmentRegression.Check(source,reopened);
        bool cancelled=false;
        try { MorphGyroidDiamond.Build(spec,null,p,new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled=true; }
        if (!cancelled) throw new InvalidDataException("Cancelled morph build still ran.");
    }
}
