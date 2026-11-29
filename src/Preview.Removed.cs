using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TpmsStudio
{
    public sealed partial class Preview
    {
        internal sealed class RemovedPart
        {
            public int Id { get; internal set; }
            public int TriangleCount { get; internal set; }
            public double VolumeMm3 { get; internal set; }
            public string VolumeText { get { return VolumeMm3.ToString("G5", CultureInfo.GetCultureInfo("ru-RU")); } }
            public V3 Minimum { get; internal set; }
            public V3 Maximum { get; internal set; }
            internal Point3D Center;
            internal Vector3D Extent;
            internal GeometryModel3D Model;
        }

        internal sealed class RemovedScene
        {
            internal RemovedPart[] Parts;
            internal Model3DGroup All;
        }

        // A second viewport shares the exact projection and draws its own depth buffer:
        // an interior island stays visible without changing the saved specimen or moving any triangles.
        readonly ModelVisual3D removedOverlay = new ModelVisual3D();
        Viewport3D removedViewport;
        RemovedMarkers removedMarkers;
        RemovedPart selectedRemoved;
        bool removedFocus;
        sealed class SavedCamera
        {
            internal Point3D Target;
            internal double Yaw, Pitch, FitYaw, FitPitch, Zoom;
        }
        SavedCamera savedRemovedCamera;

        SavedCamera CaptureCamera()
        {
            return new SavedCamera { Target=target, Yaw=yaw, Pitch=pitch, FitYaw=fitYaw, FitPitch=fitPitch, Zoom=zoom };
        }

        void RestoreCamera(SavedCamera snapshot)
        {
            target=snapshot.Target; yaw=snapshot.Yaw; pitch=snapshot.Pitch;
            fitYaw=snapshot.FitYaw; fitPitch=snapshot.FitPitch; zoom=snapshot.Zoom;
            UpdateCamera();
        }

        void AddRemovedLayers()
        {
            removedViewport = new Viewport3D { Camera = camera, IsHitTestVisible = false, Visibility=Visibility.Collapsed };
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(93,93,93)));
            lights.Children.Add(new DirectionalLight(Colors.White, new Vector3D(.4,.35,-1)));
            lights.Freeze();
            removedViewport.Children.Add(new ModelVisual3D { Content = lights });
            removedViewport.Children.Add(removedOverlay);
            Children.Add(removedViewport);
            removedMarkers = new RemovedMarkers(this) { Visibility=Visibility.Collapsed };
            Children.Add(removedMarkers);
        }

        internal static void PrepareRemoved(Scene scene, MorphRemovedBody[] bodies, CancellationToken token)
        {
            if (scene == null || bodies == null || bodies.Length == 0) return;
            var all = new Model3DGroup();
            var parts = new RemovedPart[bodies.Length];
            var material = new MaterialGroup();
            material.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(255,149,58))));
            material.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(120,51,13))));
            material.Freeze();
            for (int i=0; i<bodies.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var body = bodies[i];
                var points = new Point3DCollection(body.Mesh.Vertices.Length);
                for (int j=0; j<body.Mesh.Vertices.Length; j++)
                {
                    if ((j & 4095) == 0) token.ThrowIfCancellationRequested();
                    var p = body.Mesh.Vertices[j];
                    points.Add(new Point3D(p.X-scene.Origin.X, p.Y-scene.Origin.Y, p.Z-scene.Origin.Z));
                }
                var geometry = new MeshGeometry3D { Positions=points, TriangleIndices=new Int32Collection(body.Mesh.Indices) };
                var model = new GeometryModel3D(geometry,material) { BackMaterial=material };
                model.Freeze();
                var lo=body.Minimum; var hi=body.Maximum;
                var extent = new Vector3D(hi.X-lo.X,hi.Y-lo.Y,hi.Z-lo.Z);
                var center = new Point3D(lo.X-scene.Origin.X,lo.Y-scene.Origin.Y,lo.Z-scene.Origin.Z)+extent*.5;
                parts[i] = new RemovedPart { Id=body.Id, TriangleCount=body.TriangleCount, VolumeMm3=body.VolumeMm3,
                    Minimum=lo, Maximum=hi, Center=center, Extent=extent, Model=model };
                all.Children.Add(model);
            }
            all.Freeze();
            scene.Removed = new RemovedScene { Parts=parts, All=all };
        }

        internal void BeginRemovedView()
        {
            if (savedRemovedCamera != null || lastScene == null || lastScene.Removed == null) return;
            savedRemovedCamera = CaptureCamera();
            removedViewport.Visibility=removedMarkers.Visibility=Visibility.Visible;
            ShowRemoved(null);
        }

        internal void ShowRemoved(RemovedPart part)
        {
            if (savedRemovedCamera == null) return;
            selectedRemoved = part;
            removedOverlay.Content = part == null ? (Model3D)lastScene.Removed.All : part.Model;
            if (removedFocus || part == null) FrameRemoved(removedFocus && part != null);
            else removedMarkers.InvalidateVisual();
        }

        internal void FrameRemoved(bool focus)
        {
            if (savedRemovedCamera == null) return;
            removedFocus = focus && selectedRemoved != null;
            target = removedFocus ? selectedRemoved.Center : new Point3D();
            fitYaw = yaw; fitPitch = pitch; zoom = 1;
            UpdateCamera();
        }

        internal void EndRemovedView()
        {
            if (savedRemovedCamera == null) return;
            var snapshot=savedRemovedCamera;
            savedRemovedCamera=null; removedOverlay.Content=null; selectedRemoved=null; removedFocus=false;
            removedViewport.Visibility=removedMarkers.Visibility=Visibility.Collapsed;
            RestoreCamera(snapshot);
        }

        internal void ClearRemoved()
        {
            EndRemovedView();
            if (lastScene != null) lastScene.Removed=null;
        }

        internal static RemovedScene PrepareComparisonBody(FamilyComparisonSample sample, FamilyComparisonBody body, Spec domain,
                                                            CancellationToken token)
        {
            var mesh = sample.GetBodyMesh(body.Id,token);
            V3 lo = mesh.Vertices[0], hi = lo;
            for (int i = 1; i < mesh.Vertices.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                var p = mesh.Vertices[i];
                lo = new V3(Math.Min(lo.X,p.X), Math.Min(lo.Y,p.Y), Math.Min(lo.Z,p.Z));
                hi = new V3(Math.Max(hi.X,p.X), Math.Max(hi.Y,p.Y), Math.Max(hi.Z,p.Z));
            }
            var scene = new Scene { Origin = new Point3D(domain.XMin+(domain.XMax-domain.XMin)/2,
                domain.YMin+(domain.YMax-domain.YMin)/2,domain.ZMin+(domain.ZMax-domain.ZMin)/2) };
            PrepareRemoved(scene,new[]{new MorphRemovedBody {
                Id=body.Id, VolumeMm3=body.VolumeMm3, Mesh=mesh, Minimum=lo, Maximum=hi }},token);
            return scene.Removed;
        }

        internal void ShowComparisonBody(RemovedScene highlight)
        {
            if (lastScene == null || (highlight == null && lastScene.Removed == null)) return;
            lastScene.Removed = highlight;
            // Changing a list row keeps the current camera even if the user rotated both variants.
            savedRemovedCamera = highlight == null ? null : CaptureCamera();
            selectedRemoved = highlight == null ? null : highlight.Parts[0];
            removedOverlay.Content = selectedRemoved == null ? null : selectedRemoved.Model;
            removedViewport.Visibility = removedMarkers.Visibility =
                selectedRemoved == null ? Visibility.Collapsed : Visibility.Visible;
            removedMarkers.InvalidateVisual();
        }

        internal void ReplaceComparisonMesh(Scene scene)
        {
            var cameraState = CaptureCamera();
            ShowComparisonBody(null);
            ShowMesh(scene);
            RestoreCamera(cameraState);
        }

        sealed class RemovedMarkers : FrameworkElement
        {
            readonly Preview owner;
            readonly Pen dark = new Pen(new SolidColorBrush(Color.FromArgb(225,52,28,15)),3);
            readonly Pen amber = new Pen(new SolidColorBrush(Color.FromRgb(255,205,127)),1.3);
            internal RemovedMarkers(Preview owner)
            {
                this.owner=owner; IsHitTestVisible=false; ClipToBounds=true;
                dark.Freeze(); amber.Freeze();
            }
            protected override void OnRender(DrawingContext drawing)
            {
                if (owner.savedRemovedCamera == null || ActualWidth <= 0 || ActualHeight <= 0) return;
                double scale=ActualWidth/owner.camera.Width;
                Vector3D outward,right,up;
                Axes(owner.yaw,owner.pitch,out outward,out right,out up);
                if(owner.selectedRemoved != null) DrawMark(drawing,owner.selectedRemoved,right,up,scale);
                else foreach (var item in owner.lastScene.Removed.Parts) DrawMark(drawing,item,right,up,scale);
            }
            void DrawMark(DrawingContext drawing,RemovedPart part,Vector3D right,Vector3D up,double scale)
            {
                double span=Math.Max(Span(part.Extent,right),Span(part.Extent,up))*scale;
                if(span>=20) return;
                Vector3D delta=part.Center-owner.target;
                var p=new Point(ActualWidth*.5+Vector3D.DotProduct(delta,right)*scale,
                                ActualHeight*.5-Vector3D.DotProduct(delta,up)*scale);
                double radius=Math.Max(6,span*.55+2);
                if(p.X < -radius || p.Y < -radius || p.X > ActualWidth+radius || p.Y > ActualHeight+radius) return;
                drawing.DrawEllipse(null,dark,p,radius,radius);
                drawing.DrawEllipse(null,amber,p,radius,radius);
            }
        }
    }
}
