using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TpmsStudio
{
    public sealed partial class Preview
    {
        readonly ModelVisual3D pathOverlay=new ModelVisual3D();
        PathMarks pathMarks;
        SavedCamera savedPathCamera;
        MorphClearanceResult shownPath;
        Point3D pathCenter, pathWall;
        Point3D[] pathPoints;
        bool pathFocus;
        double pathFocusWidth;

        void AddPathLayer()
        {
            removedViewport.Children.Add(pathOverlay);
            pathMarks=new PathMarks(this) { Visibility=Visibility.Collapsed };
            Children.Add(pathMarks);
        }

        internal void BeginPathView()
        {
            if (lastScene!=null && savedPathCamera==null) savedPathCamera=CaptureCamera();
        }

        Point3D PathPoint(V3 p)
        {
            return new Point3D(p.X-lastScene.Origin.X,p.Y-lastScene.Origin.Y,p.Z-lastScene.Origin.Z);
        }

        internal void DisplayPath(MorphClearanceResult result,bool preserveView=false)
        {
            if (savedPathCamera==null || result==shownPath) return;
            shownPath=result;
            if (result==null)
            {
                bool restore=pathFocus || !preserveView;
                pathOverlay.Content=null;
                pathPoints=null;
                pathFocus=false;
                pathMarks.Visibility=removedViewport.Visibility=Visibility.Collapsed;
                if (restore) RestoreCamera(savedPathCamera);
                return;
            }
            pathPoints=Array.ConvertAll(result.Path,PathPoint);
            pathCenter=PathPoint(result.Bottleneck);
            pathWall=PathPoint(result.NearestSurface);
            pathFocusWidth=Math.Max(result.PathDiameterMm*5,result.StepMm*5);
            double radius=Math.Max(0,result.LowerDiameterMm/2);
            double stroke=result.StepMm>0 ? Math.Min(result.StepMm*.12,Math.Max(radius*.055,result.StepMm*.012)) : radius*.05;
            var route=new MeshGeometry3D();
            for (int i=1;i<pathPoints.Length;i++) PathSegment(route,pathPoints[i-1],pathPoints[i],stroke);

            var clearance=new MeshGeometry3D();
            PathSegment(clearance,pathCenter,pathWall,stroke*.8);
            // Three circles at the certified physical radius; the overview's ring is a separate screen marker.
            if (radius>0)
            {
                for (int plane=0;plane<3;plane++)
                {
                    Point3D previous=new Point3D();
                    for (int i=0;i<=48;i++)
                    {
                        double angle=2*Math.PI*i/48;
                        double a=radius*Math.Cos(angle), b=radius*Math.Sin(angle);
                        var delta=plane==0 ? new Vector3D(a,b,0) : plane==1 ? new Vector3D(a,0,b) : new Vector3D(0,a,b);
                        var next=pathCenter+delta;
                        if (i>0) PathSegment(clearance,previous,next,Math.Min(radius*.023,stroke*.6));
                        previous=next;
                    }
                }
            }
            var group=new Model3DGroup();
            group.Children.Add(EmissiveMesh(route,43,222,249));
            group.Children.Add(EmissiveMesh(clearance,255,190,83));
            group.Freeze();
            pathOverlay.Content=group;
            pathMarks.Visibility=removedViewport.Visibility=Visibility.Visible;
            if (pathFocus) FramePath(true);
            else pathMarks.InvalidateVisual();
        }

        // Two crossed ribbons put the centreline at the actual 3D sample locations.
        static void PathSegment(MeshGeometry3D mesh,Point3D a,Point3D b,double halfWidth)
        {
            var direction=b-a;
            if (direction.LengthSquared<1e-30) return;
            direction.Normalize();
            var reference=Math.Abs(direction.Z)<.9 ? new Vector3D(0,0,1) : new Vector3D(0,1,0);
            var u=Vector3D.CrossProduct(direction,reference);
            u.Normalize();
            var v=Vector3D.CrossProduct(direction,u)*halfWidth;
            u*=halfWidth;
            Quad(mesh,a-u,b-u,b+u,a+u);
            Quad(mesh,a-v,b-v,b+v,a+v);
        }

        internal void FramePath(bool focus)
        {
            if (savedPathCamera==null || shownPath==null) return;
            pathFocus=focus;
            target=focus ? pathCenter : new Point3D();
            fitYaw=yaw; fitPitch=pitch; zoom=1;
            UpdateCamera();
        }

        internal void EndPathView()
        {
            if (savedPathCamera==null) return;
            var snapshot=savedPathCamera;
            savedPathCamera=null; shownPath=null; pathPoints=null; pathFocus=false;
            pathOverlay.Content=null;
            pathMarks.Visibility=removedViewport.Visibility=Visibility.Collapsed;
            RestoreCamera(snapshot);
        }

        sealed class PathMarks : FrameworkElement
        {
            readonly Preview owner;
            readonly Pen dark=new Pen(new SolidColorBrush(Color.FromRgb(16,43,52)),4);
            readonly Pen cyan=new Pen(new SolidColorBrush(Color.FromRgb(70,231,255)),2);
            readonly Pen amber=new Pen(new SolidColorBrush(Color.FromRgb(255,188,74)),2);
            internal PathMarks(Preview owner)
            {
                this.owner=owner; IsHitTestVisible=false; ClipToBounds=true;
                dark.Freeze(); cyan.Freeze(); amber.Freeze();
            }

            protected override void OnRender(DrawingContext dc)
            {
                var points=owner.pathPoints;
                if (points==null || points.Length<2 || ActualWidth<=0 || ActualHeight<=0) return;
                double scale=ActualWidth/owner.camera.Width;
                Vector3D direction,right,up;
                Axes(owner.yaw,owner.pitch,out direction,out right,out up);
                Func<Point3D,Point> project=delegate(Point3D p) {
                    var d=p-owner.target;
                    return new Point(ActualWidth*.5+Vector3D.DotProduct(d,right)*scale,
                        ActualHeight*.5-Vector3D.DotProduct(d,up)*scale);
                };
                // Fixed-pixel strokes keep an internal route legible from the whole-part view.
                var trace=new StreamGeometry();
                using (var drawing=trace.Open())
                {
                    drawing.BeginFigure(project(points[0]),false,false);
                    for (int i=1;i<points.Length;i++) drawing.LineTo(project(points[i]),true,false);
                }
                trace.Freeze();
                dc.DrawGeometry(null,dark,trace); dc.DrawGeometry(null,cyan,trace);
                if (owner.poreSlices!=null)
                {
                    dc.DrawEllipse(Brushes.MediumSpringGreen,dark,project(points[0]),5,5);
                    dc.DrawEllipse(Brushes.SandyBrown,dark,project(points[points.Length-1]),5,5);
                }
                var center=project(owner.pathCenter);
                var wall=project(owner.pathWall);
                dc.DrawLine(dark,center,wall); dc.DrawLine(amber,center,wall);
                double ring=owner.shownPath.LowerDiameterMm*.5*scale;
                if (ring<8)
                {
                    dc.DrawEllipse(null,dark,center,7,7); dc.DrawEllipse(null,amber,center,7,7);
                }
                else
                {
                    dc.DrawEllipse(Brushes.Orange,null,center,2,2);
                    dc.DrawEllipse(Brushes.White,amber,wall,2.5,2.5);
                }
            }
        }
    }
}
