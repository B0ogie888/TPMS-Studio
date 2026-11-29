using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TpmsStudio
{
    // Coordinates are in the source STL throughout. Only rendering subtracts Scene.Origin.
    internal sealed class PoreSlice
    {
        internal GradingAxis Axis;
        internal double Position, Radius;
        internal V3 Center;
        internal bool Selected, Valid;

        internal PorePort ToPort()
        {
            return Radius > 0 ? new PorePort(Axis,Center,Radius) : new PorePort(Axis,Position);
        }
    }

    public sealed partial class Preview
    {
        PorePlanes porePlanes;
        PoreSlice[] poreSlices;
        Spec poreBounds;
        int activePore;
        bool pickingPore;
        internal event Action<V3> PorePicked;
        internal event Action<string> PorePickMissed;
        internal event Action PoreViewChanged;

        void AddPoreLayer()
        {
            porePlanes = new PorePlanes(this) { IsHitTestVisible=false, Visibility=Visibility.Collapsed };
            Children.Add(porePlanes);
        }

        internal void SetPorePlanes(Spec region,PoreSlice[] slices,int active,bool picking)
        {
            poreBounds=region;
            poreSlices=slices;
            activePore=active;
            pickingPore=picking && slices!=null && slices[active].Valid;
            porePlanes.Visibility=slices==null ? Visibility.Collapsed : Visibility.Visible;
            porePlanes.InvalidateVisual();
        }

        internal void PickPoreAt(Point pixel)
        {
            if (!pickingPore || lastScene==null || ActualWidth<=0 || ActualHeight<=0) return;
            var slice=poreSlices[activePore];
            Vector3D direction,right,up;
            Axes(yaw,pitch,out direction,out right,out up);
            double unit=camera.Width/ActualWidth;
            Point3D ray=camera.Position+right*((pixel.X-ActualWidth/2)*unit)+up*((ActualHeight/2-pixel.Y)*unit);
            var world=new V3(ray.X+lastScene.Origin.X,ray.Y+lastScene.Origin.Y,ray.Z+lastScene.Origin.Z);
            double axial=slice.Axis==GradingAxis.X ? direction.X : slice.Axis==GradingAxis.Y ? direction.Y : direction.Z;
            if (Math.Abs(axial)<1e-6)
            {
                if (PorePickMissed!=null) PorePickMissed("Срез виден с ребра. Поверните деталь или нажмите «Изометрия».");
                return;
            }
            double depth=(GradedProfile.Coordinate(world,slice.Axis)-slice.Position)/axial;
            var p=new V3(world.X-depth*direction.X,world.Y-depth*direction.Y,world.Z-depth*direction.Z);
            if (slice.Axis==GradingAxis.X) p.X=slice.Position;
            else if (slice.Axis==GradingAxis.Y) p.Y=slice.Position;
            else p.Z=slice.Position;
            if (p.X<poreBounds.XMin || p.X>poreBounds.XMax || p.Y<poreBounds.YMin || p.Y>poreBounds.YMax ||
                p.Z<poreBounds.ZMin || p.Z>poreBounds.ZMax)
            {
                if (PorePickMissed!=null) PorePickMissed("Нажмите внутри цветной рамки среза.");
                return;
            }
            if (PorePicked!=null) PorePicked(p);
        }

        sealed class PorePlanes : FrameworkElement
        {
            readonly Preview owner;
            static readonly Brush[] inks={new SolidColorBrush(Color.FromRgb(106,235,163)),new SolidColorBrush(Color.FromRgb(255,174,94))};
            static readonly Brush[] fills={new SolidColorBrush(Color.FromArgb(16,106,235,163)),new SolidColorBrush(Color.FromArgb(16,255,174,94))};
            static readonly Brush labelBackground=new SolidColorBrush(Color.FromArgb(224,20,37,46));
            static readonly Typeface labelFont=new Typeface("Segoe UI");
            internal PorePlanes(Preview owner) { this.owner=owner; ClipToBounds=true; }

            protected override void OnRender(DrawingContext dc)
            {
                if (owner.poreSlices==null || owner.lastScene==null || ActualWidth<=0 || ActualHeight<=0) return;
                Vector3D direction,right,up;
                Axes(owner.yaw,owner.pitch,out direction,out right,out up);
                double scale=ActualWidth/owner.camera.Width;
                Func<V3,Point> project=delegate(V3 world) {
                    var delta=owner.PathPoint(world)-owner.target;
                    return new Point(ActualWidth/2+Vector3D.DotProduct(delta,right)*scale,
                                     ActualHeight/2-Vector3D.DotProduct(delta,up)*scale);
                };
                DrawPort(dc,1-owner.activePore,project);
                DrawPort(dc,owner.activePore,project);
            }

            static V3 PlanePoint(GradingAxis axis,double coordinate,double a,double b)
            {
                if (axis==GradingAxis.X) return new V3(coordinate,a,b);
                if (axis==GradingAxis.Y) return new V3(b,coordinate,a);
                return new V3(a,b,coordinate);
            }

            void DrawPort(DrawingContext dc,int id,Func<V3,Point> project)
            {
                var s=owner.poreSlices[id];
                bool editing=owner.pickingPore && owner.activePore==id;
                if (!s.Valid || (!s.Selected && !editing)) return;
                var box=owner.poreBounds;
                int axis=(int)s.Axis, a=(axis+1)%3, b=(axis+2)%3;
                double[] lo={box.XMin,box.YMin,box.ZMin}, hi={box.XMax,box.YMax,box.ZMax};
                var points=new[] {project(PlanePoint(s.Axis,s.Position,lo[a],lo[b])),project(PlanePoint(s.Axis,s.Position,hi[a],lo[b])),
                                  project(PlanePoint(s.Axis,s.Position,hi[a],hi[b])),project(PlanePoint(s.Axis,s.Position,lo[a],hi[b]))};
                var pen=new Pen(inks[id],editing ? 2.4 : 1.3);
                if (!s.Selected || s.Radius>0) pen.DashStyle=DashStyles.Dash;
                var frame=new StreamGeometry();
                using (var path=frame.Open())
                {
                    path.BeginFigure(points[0],true,true);
                    for (int i=1;i<4;i++) path.LineTo(points[i],true,false);
                }
                dc.DrawGeometry(editing || s.Radius==0 ? fills[id] : null,pen,frame);
                owner.DrawPoreSection(dc,s.Axis,s.Position,project,inks[id],editing);
                Point anchor=points[0];
                foreach (Point p in points)
                    if ((id==0 && p.X<anchor.X) || (id==1 && p.X>anchor.X)) anchor=p;
                if (s.Radius>0 && s.Selected)
                {
                    var ring=new StreamGeometry();
                    using (var path=ring.Open())
                    {
                        for (int i=0;i<64;i++)
                        {
                            double theta=i*Math.PI/32;
                            V3 offset=PlanePoint(s.Axis,0,s.Radius*Math.Cos(theta),s.Radius*Math.Sin(theta));
                            Point p=project(new V3(s.Center.X+offset.X,s.Center.Y+offset.Y,s.Center.Z+offset.Z));
                            if (i==0) path.BeginFigure(p,true,true); else path.LineTo(p,true,false);
                        }
                    }
                    dc.DrawGeometry(fills[id],new Pen(inks[id],2.4),ring);
                    anchor=project(s.Center);
                    dc.DrawEllipse(inks[id],null,anchor,3,3);
                }
                var caption=new FormattedText((id==0 ? "Вход  " : "Выход  ")+s.Axis+" = "+s.Position.ToString("G5",CultureInfo.GetCultureInfo("ru-RU")),
                    CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,labelFont,12,inks[id],VisualTreeHelper.GetDpi(this).PixelsPerDip);
                Point label=new Point(anchor.X+(id==0 ? -caption.Width-9 : 5),anchor.Y+(id==0 ? 4 : -caption.Height-5));
                label.X=Math.Max(3,Math.Min(label.X,ActualWidth-caption.Width-8));
                label.Y=Math.Max(2,Math.Min(label.Y,ActualHeight-caption.Height-5));
                dc.DrawRoundedRectangle(labelBackground,null,new Rect(label.X-3,label.Y-1,caption.Width+6,caption.Height+2),3,3);
                dc.DrawText(caption,label);
            }
        }
    }
}
