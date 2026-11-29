using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class DepthRegression
{
    static readonly CancellationToken None = CancellationToken.None;

    static void Require(bool condition, string detail)
    {
        if (!condition) throw new InvalidDataException(detail);
    }

    static Spec SpecFor(Plate p, double period, int samples)
    {
        return new Spec { Kind=SurfaceKind.Gyroid, Period=period, Samples=samples, Thickness=.6,
            XMin=p.XMin, XMax=p.XMax, YMin=p.YMin, YMax=p.YMax, ZMin=p.ZMin, ZMax=p.ZMax };
    }

    static int[] OnPlane(MeshData mesh, bool alongX, double level)
    {
        var faces = new List<int>();
        for (int i = 0; i < mesh.Indices.Length; i += 3)
        {
            bool all = true;
            for (int j=0; j<3; j++)
            {
                V3 v = mesh.Vertices[mesh.Indices[i+j]];
                all &= (alongX ? v.X : v.Y) == level;
            }
            if (all) faces.Add(i/3);
        }
        return faces.ToArray();
    }

    static void CheckSurface(Plate sleeve)
    {
        var boundary = sleeve.BoundaryMesh;
        Require(sleeve.FaceCount==384,"Unexpected reference sleeve.");
        int[] outer = DepthSurface.GrowPatch(boundary,0,25,None);
        int[] inner = DepthSurface.GrowPatch(boundary,2,25,None);
        int[] top = DepthSurface.GrowPatch(boundary,4,25,None);
        Require(outer.Length==96 && inner.Length==96 && top.Length==96,"Smooth selection crossed a sharp rim.");
        Require(!outer.Intersect(inner).Any() && !outer.Intersect(top).Any(),"Different patches overlap.");
        Require(DepthSurface.GrowPatch(boundary,0,180,None).Length==384,"Connected source shell was split.");
        var s = DepthSurface.Create(sleeve,outer,None);
        var hole = DepthSurface.Create(sleeve,inner,None);
        var both = DepthSurface.Create(sleeve,outer.Concat(inner).ToArray(),None);
        var innerPoint = new V3(4.5,0,6);
        Require(s.Distance(innerPoint)>5,"An unselected hole was used as a depth origin.");
        GradedRegression.Near(hole.Distance(innerPoint),0,1e-8,"Hole as explicit selection");
        GradedRegression.Near(both.Distance(innerPoint),0,1e-8,"Union of surface patches");

        int f = outer[0]*3;
        V3 a=boundary.Vertices[boundary.Indices[f]], b=boundary.Vertices[boundary.Indices[f+1]], c=boundary.Vertices[boundary.Indices[f+2]];
        var single = DepthSurface.Create(sleeve,new[]{outer[0]},None);
        var centroid = new V3((a.X+b.X+c.X)/3,(a.Y+b.Y+c.Y)/3,(a.Z+b.Z+c.Z)/3);
        V3 n=V3.Cross(V3.Minus(b,a),V3.Minus(c,a)); double length=Math.Sqrt(V3.Dot(n,n));
        GradedRegression.Near(single.Distance(new V3(centroid.X+n.X/length,centroid.Y+n.Y/length,centroid.Z+n.Z/length)),1,1e-9,"Exact perpendicular distance");
        // This lies beyond vertex a, in its vertex Voronoi region.
        V3 u=V3.Minus(a,centroid);
        GradedRegression.Near(single.Distance(new V3(a.X+u.X,a.Y+u.Y,a.Z+u.Z)),Math.Sqrt(V3.Dot(u,u)),1e-8,"Distance beyond patch boundary");
    }

    // Exact volume at distance >= d from all four exterior sides of a rectangular
    // through-frame. Clip each float32 STL triangle to the inset rectangle, then
    // integrate (0,0,z-zmin) over its remaining polygon. All new vertical cut
    // faces have zero flux. This remains valid with holes or several components.
    static int Clip(V3[] src,int count,V3[] dst,bool x,double bound,bool keepAbove)
    {
        int n=0;
        if(count==0)return 0;
        V3 prev=src[count-1];
        double prevD=(x?prev.X:prev.Y)-bound;
        bool prevInside=keepAbove ? prevD>=0 : prevD<=0;
        for(int i=0;i<count;i++)
        {
            V3 next=src[i];
            double nextD=(x?next.X:next.Y)-bound;
            bool nextInside=keepAbove ? nextD>=0 : nextD<=0;
            if(prevInside!=nextInside)
            {
                double t=prevD/(prevD-nextD);
                dst[n++]=new V3(prev.X+t*(next.X-prev.X),prev.Y+t*(next.Y-prev.Y),prev.Z+t*(next.Z-prev.Z));
            }
            if(nextInside)dst[n++]=next;
            prev=next; prevD=nextD; prevInside=nextInside;
        }
        return n;
    }

    static double[] DeepVolume(string path, Plate p, double[] depth)
    {
        var volume = new double[depth.Length];
        var triangle=new V3[3]; var a=new V3[12]; var b=new V3[12];
        using(var input=new BinaryReader(File.OpenRead(path)))
        {
            input.BaseStream.Position=80; uint faces=input.ReadUInt32();
            for(int f=0;f<faces;f++)
            {
                input.BaseStream.Position+=12;
                for(int k=0;k<3;k++) triangle[k]=new V3(input.ReadSingle(),input.ReadSingle(),input.ReadSingle());
                input.ReadUInt16();
                for(int j=0;j<depth.Length;j++)
                {
                    double d=depth[j];
                    int n=Clip(triangle,3,a,true,p.XMin+d,true);
                    n=Clip(a,n,b,true,p.XMax-d,false);
                    n=Clip(b,n,a,false,p.YMin+d,true);
                    n=Clip(a,n,b,false,p.YMax-d,false);
                    for(int k=1;k+1<n;k++)
                    {
                        V3 cross=V3.Cross(V3.Minus(b[k],b[0]),V3.Minus(b[k+1],b[0]));
                        volume[j]+=cross.Z*(b[0].Z+b[k].Z+b[k+1].Z-3*p.ZMin)/6;
                    }
                }
            }
        }
        return volume;
    }

    static void VerifyPlateaus(DepthResult result,double[] targets,double[] original,double[] fill)
    {
        Require(result.PlateauPercent.Length==targets.Length && result.ThicknessMm.Length==targets.Length &&
            result.PlateauErrorPercent.Length==targets.Length,"Wrong number of depth plateaus.");
        var measured=new double[targets.Length];
        for(int i=0;i<targets.Length;i++)
        {
            measured[i]=100*(1-fill[i]/original[i]);
            GradedRegression.Near(measured[i],targets[i],1.25,"Independent depth plateau target "+(i+1));
            GradedRegression.Near(result.PlateauPercent[i],measured[i],.6,"Reported porosity of plateau "+(i+1));
            GradedRegression.Near(result.PlateauVolumeMm3[i],original[i],original[i]*.025,"Depth plateau input volume");
            GradedRegression.Near(result.PlateauMaterialMm3[i],fill[i],original[i]*.015,"Depth plateau material volume");
            Require(result.PlateauErrorPercent[i]>=0 && !double.IsInfinity(result.PlateauErrorPercent[i]),"Invalid quadrature estimate.");
        }
        Console.WriteLine("Depth plateaus, targets {0}; measured independently in STL {1} %.",
            String.Join("/",targets),String.Join("/",measured.Select(v=>v.ToString("F3"))));
    }

    static MeshData Cube(double halfSide)
    {
        var points = new V3[8];
        for (int k = 0; k < points.Length; k++)
            points[k] = new V3((k & 1) == 0 ? -halfSide : halfSide,
                               (k & 2) == 0 ? -halfSide : halfSide,
                               (k & 4) == 0 ? -halfSide : halfSide);
        return new MeshData { Vertices = points, Indices = new[] {
            0,2,3, 0,3,1, 4,5,7, 4,7,6, 0,1,5, 0,5,4,
            2,6,7, 2,7,3, 0,4,6, 0,6,2, 1,3,7, 1,7,5
        } };
    }

    static void CheckInternalCavity()
    {
        var outer = Cube(8);
        var cavity = Cube(2);
        var body = Plate.FromMesh(new MeshData {
            Vertices = outer.Vertices.Concat(cavity.Vertices).ToArray(),
            Indices = outer.Indices.Concat(cavity.Indices.Select(i => i + outer.Vertices.Length)).ToArray()
        });
        int[] selected = DepthSurface.GrowPatch(body.BoundaryMesh, 12, 180, None);
        Require(selected.Length == 12, "The cavity selection reached the outer shell.");
        var profile = new DepthProfile {
            FaceIndices = selected, Targets = new double[] { 50, 75 },
            Centers = new double[] { 3 }, Widths = new double[] { 1.5 }
        };
        var result = DepthGyroid.Build(SpecFor(body, 6, 12), body, profile, None);
        // The outer parallel volume of a cube comprises six face prisms,
        // twelve quarter cylinders and eight spherical octants. The cavity is empty.
        double d = 2.25, side = 4;
        double exact = 6*side*side*d + 3*Math.PI*side*d*d + 4*Math.PI*d*d*d/3;
        GradedRegression.Near(result.PlateauVolumeMm3[0], exact, exact*.015, "Rounded layer around a cubic cavity");
        GradedRegression.Near(result.PlateauPercent[0], 50, 1, "Wall of a closed cavity");
        GradedRegression.Near(result.PlateauPercent[1], 75, 1, "Far from a closed cavity");
    }

    static void CheckFamilies(string path, Plate plate)
    {
        var spec = SpecFor(plate,4,12);
        var profile = new DepthProfile { FaceIndices=OnPlane(plate.BoundaryMesh,true,plate.XMin),
            Targets=new double[] {50,80}, Centers=new double[] {10}, Widths=new double[] {4} };
        // With the complete flat end face selected, depth is exactly x-XMin.
        var lo = new List<double> {plate.XMin,plate.XMin+12};
        var hi = new List<double> {plate.XMin+8,plate.XMax};
        double area = (plate.YMax-plate.YMin)*(plate.ZMax-plate.ZMin);
        var region = new double[] {(hi[0]-lo[0])*area,(hi[1]-lo[1])*area};
        foreach (SurfaceKind kind in Enum.GetValues(typeof(SurfaceKind)))
        {
            spec.Kind = kind;
            var result = DepthStructures.Build(spec,plate,profile,None);
            StlRegression.VerifyExport(result.Mesh,spec,path);
            var material = GradedRegression.ReadSlabs(path,GradingAxis.X,lo,hi);
            VerifyPlateaus(result,profile.Targets,region,material);
            for (int i = 0; i < region.Length; i++)
                GradedRegression.Near(100*(1-material[i]/region[i]),profile.Targets[i],1,"STL depth target for " + kind);
            GradedRegression.CheckFirstPlateauGeometry(spec,plate,result.Mesh,result.ThicknessMm[0]);
        }
        spec.Kind = SurfaceKind.SchwarzP;
        profile.Targets[0] = .01;
        try { DepthStructures.Build(spec,plate,profile,None); }
        catch (ArgumentException e)
        {
            if (e.Message.Contains("плато 1") && e.Message.Contains("диапазон")) return;
            throw;
        }
        throw new InvalidDataException("Accepted an unreachable depth target.");
    }

    public static void Run(string path,string sleevePath)
    {
        CheckSurface(Plate.ReadStl(sleevePath));
        var example=ProjectFile.Read(Path.Combine(Path.GetDirectoryName(sleevePath),"gyroid-surface-depth.tpms.json"));
        var sleeve=example.RestorePlate();
        var exampleSpec=example.ToSpec();
        var exampleProfile=example.RestoreDepth(sleeve);
        Require(exampleProfile.FaceIndices.SequenceEqual(DepthSurface.GrowPatch(sleeve.BoundaryMesh,0,25,None)),
            "The example must select the complete outer flank only.");
        var exampleResult=DepthGyroid.Build(exampleSpec,sleeve,exampleProfile,None);
        double measuredVolume=StlRegression.VerifyExport(exampleResult.Mesh,exampleSpec,path);
        GradedRegression.Near(100*(1-measuredVolume/sleeve.VolumeMm3),exampleResult.Percent,.001,"Demo STL porosity");
        // Independent voxel measurement of the reference STL at 0.10437 mm pitch.
        var reference=new double[]{49.9474,65.0024,79.9459};
        for(int i=0;i<reference.Length;i++)
            GradedRegression.Near(exampleResult.PlateauPercent[i],reference[i],.5,"Reference sleeve layer "+(i+1));

        var plate=Plate.FromOutline(new[]{new V3(-10,0,0),new V3(10,0,0),new V3(10,12,0),new V3(-10,12,0)},0,3);
        CheckFamilies(path,plate);
        var spec=SpecFor(plate,4,12);
        var prof=new DepthProfile { FaceIndices=OnPlane(plate.BoundaryMesh,true,-10),
            Targets=new double[]{50,72,60,78}, Centers=new double[]{3,8,14}, Widths=new double[]{1.5,2,1.5} };
        var model=DepthGyroid.Build(spec,plate,prof,None);
        StlRegression.VerifyExport(model.Mesh,spec,path);
        var lo=new List<double>{-10,-6.25,-1,4.75}; var hi=new List<double>{-7.75,-3,3.25,10};
        var domain=lo.Select((x,i)=>(hi[i]-x)*36).ToArray();
        VerifyPlateaus(model,prof.Targets,domain,GradedRegression.ReadSlabs(path,GradingAxis.X,lo,hi));

        Geometry.WriteStl(PlateRegression.Frame(),path);
        var frame=Plate.ReadStl(path);
        var faces=frame.BoundaryMesh;
        var ring=new DepthProfile { FaceIndices=OnPlane(faces,true,0).Concat(OnPlane(faces,true,20))
            .Concat(OnPlane(faces,false,0)).Concat(OnPlane(faces,false,16)).ToArray(),
            Targets=new double[]{50,65,80},Centers=new double[]{1.5,3.5},Widths=new double[]{1,1} };
        double[] boundaries={0,1,2,3,4};
        double[] inputVolume=DeepVolume(path,frame,boundaries);
        spec=SpecFor(frame,4,16);
        var ringResult=DepthGyroid.Build(spec,frame,ring,None);
        StlRegression.VerifyExport(ringResult.Mesh,spec,path);
        double[] filled=DeepVolume(path,frame,boundaries);
        VerifyPlateaus(ringResult,ring.Targets,new[]{inputVolume[0]-inputVolume[1],inputVolume[2]-inputVolume[3],inputVolume[4]},
            new[]{filled[0]-filled[1],filled[2]-filled[3],filled[4]});

        var equal = new DepthProfile { FaceIndices=prof.FaceIndices, Targets=new double[]{65,65},
            Centers=new double[]{8}, Widths=new double[]{.1} };
        var flatSpec=SpecFor(plate,4,12);
        Geometry.WriteStl(DepthGyroid.Build(flatSpec,plate,equal,None).Mesh,path);
        byte[] asLayers=File.ReadAllBytes(path);
        Geometry.WriteStl(Porosity.Build(flatSpec,plate,65,None).Mesh,path);
        Require(asLayers.SequenceEqual(File.ReadAllBytes(path)),"Equal depth targets changed the uniform STL.");

        bool rejected=false;
        var missing=new DepthProfile { FaceIndices=ring.FaceIndices, Targets=new double[]{55,75},
            Centers=new double[]{16}, Widths=new double[]{2} };
        try { DepthGyroid.Build(spec,frame,missing,None); }
        catch(ArgumentException) { rejected=true; }
        Require(rejected,"A layer entirely beyond the part was accepted.");

        CheckInternalCavity();

        bool cancelled=false;
        try { DepthGyroid.Build(spec,frame,ring,new CancellationToken(true)); }
        catch(OperationCanceledException) { cancelled=true; }
        Require(cancelled,"Depth build ignored cancellation.");
    }
}
