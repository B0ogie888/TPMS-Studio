using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TpmsStudio
{
    public sealed partial class Preview
    {
        Scene lastScene;
        MeshData pickingMesh;
        Point3D pickingCenter;
        Point3DCollection pickPositions;
        Point pickStart;
        bool maybePick;
        internal event Action<int> FacePicked;
        internal bool IsPicking { get { return pickingMesh != null; } }

        internal void ShowPickingMesh(Plate plate, MeshData boundary, HashSet<int> selected)
        {
            if (!ReferenceEquals(pickingMesh, boundary))
            {
                pickingMesh = boundary;
                pickingCenter = new Point3D((plate.XMax+plate.XMin)/2, (plate.YMax+plate.YMin)/2, (plate.ZMax+plate.ZMin)/2);
                var nextSize = new Vector3D(plate.XMax-plate.XMin, plate.YMax-plate.YMin, plate.ZMax-plate.ZMin);
                if (nextSize != size) target = new Point3D();
                size = nextSize;
                double radius = Math.Max(.0001, size.Length/2);
                floor.Content = BuildFloor(radius, -size.Z/2-radius*.027);
                boundsModel = BuildFrame(size, radius);
                SetBoundsVisible(showBounds);
                pickPositions = new Point3DCollection(boundary.Vertices.Length);
                foreach (V3 v in boundary.Vertices)
                    pickPositions.Add(new Point3D(v.X-pickingCenter.X, v.Y-pickingCenter.Y, v.Z-pickingCenter.Z));
                pickPositions.Freeze();
                UpdateCamera();
            }
            var ordinary = new Int32Collection(boundary.Indices.Length-selected.Count*3);
            var highlighted = new Int32Collection(selected.Count*3);
            for (int i=0; i<boundary.Indices.Length; i+=3)
            {
                var indices = selected.Contains(i/3) ? highlighted : ordinary;
                indices.Add(boundary.Indices[i]); indices.Add(boundary.Indices[i+1]); indices.Add(boundary.Indices[i+2]);
            }
            var group = new Model3DGroup();
            AddPickingPart(group, ordinary, Color.FromRgb(144,173,174));
            AddPickingPart(group, highlighted, Color.FromRgb(255,168,65));
            group.Freeze();
            specimen.Content = group;
        }

        void AddPickingPart(Model3DGroup group, Int32Collection indices, Color color)
        {
            if (indices.Count == 0) return;
            var geometry = new MeshGeometry3D {Positions=pickPositions, TriangleIndices=indices};
            var material = new DiffuseMaterial(new SolidColorBrush(color));
            group.Children.Add(new GeometryModel3D(geometry,material) {BackMaterial=material});
        }

        internal void EndPicking()
        {
            if (pickingMesh == null) return;
            pickingMesh = null; pickPositions = null; maybePick = false;
            ApplyScene(lastScene);
        }

        internal void PickAt(Point pixel)
        {
            if (pickingMesh == null || ActualWidth <= 0 || ActualHeight <= 0) return;
            Vector3D outward, right, up;
            Axes(yaw, pitch, out outward, out right, out up);
            double unit = camera.Width/ActualWidth;
            Point3D rayStart = camera.Position + right*((pixel.X-ActualWidth/2)*unit) + up*((ActualHeight/2-pixel.Y)*unit);
            var origin = new V3(rayStart.X+pickingCenter.X, rayStart.Y+pickingCenter.Y, rayStart.Z+pickingCenter.Z);
            int hit = HitFace(pickingMesh, origin, new V3(-outward.X,-outward.Y,-outward.Z));
            var handler = FacePicked;
            if (handler != null) handler(hit);
        }

        static int HitFace(MeshData body, V3 origin, V3 direction)
        {
            int result = -1;
            double nearest = double.PositiveInfinity;
            for (int i=0; i<body.Indices.Length; i+=3)
            {
                V3 a = body.Vertices[body.Indices[i]];
                V3 ab = V3.Minus(body.Vertices[body.Indices[i+1]],a), ac = V3.Minus(body.Vertices[body.Indices[i+2]],a);
                V3 p = V3.Cross(direction,ac);
                double det = V3.Dot(ab,p);
                if (Math.Abs(det) <= 1e-14*Math.Sqrt(V3.Dot(ab,ab)*V3.Dot(ac,ac))) continue;
                V3 offset = V3.Minus(origin,a);
                double u = V3.Dot(offset,p)/det;
                if (u < -1e-10 || u > 1+1e-10) continue;
                V3 q = V3.Cross(offset,ab);
                double v = V3.Dot(direction,q)/det;
                if (v < -1e-10 || u+v > 1+1e-10) continue;
                double distance = V3.Dot(ac,q)/det;
                if (distance > 0 && distance < nearest) { nearest=distance; result=i/3; }
            }
            return result;
        }
    }
}
