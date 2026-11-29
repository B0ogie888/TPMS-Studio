using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace TpmsStudio
{
    public sealed partial class Preview : Grid
    {
        private const double Radians = Math.PI / 180.0;
        private readonly OrthographicCamera camera = new OrthographicCamera();
        private readonly ModelVisual3D specimen = new ModelVisual3D();
        private readonly ModelVisual3D floor = new ModelVisual3D();
        private readonly ModelVisual3D bounds = new ModelVisual3D();
        private readonly OrientationGuide orientation = new OrientationGuide();
        private Model3D boundsModel;
        private Vector3D size = new Vector3D(40, 32, 12);
        private Point3D target = new Point3D();
        private double yaw, pitch, fitYaw, fitPitch, zoom;
        private bool showBounds = true;
        private bool dragging, panning;
        private Point lastMouse;
        internal event Action ViewChanged;
        internal void MatchView(Preview source) { RestoreCamera(source.CaptureCamera()); }

        public Preview()
        {
            ClipToBounds = true;
            var background = new RadialGradientBrush(Color.FromRgb(26, 45, 54), Color.FromRgb(16, 26, 35));
            background.RadiusX = .86;
            background.RadiusY = .78;
            background.Center = background.GradientOrigin = new Point(.48, .45);
            background.Freeze();
            Background = background;

            var viewport = new Viewport3D { Camera = camera, IsHitTestVisible = false };
            var lights = new Model3DGroup();
            lights.Children.Add(new AmbientLight(Color.FromRgb(68, 82, 92)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(228, 240, 239), new Vector3D(.6, .25, -1)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(104, 144, 161), new Vector3D(-1, .62, -.15)));
            lights.Children.Add(new DirectionalLight(Color.FromRgb(89, 141, 135), new Vector3D(.2, -1, -.2)));
            lights.Freeze();
            viewport.Children.Add(new ModelVisual3D { Content = lights });
            viewport.Children.Add(floor);
            viewport.Children.Add(specimen);
            viewport.Children.Add(bounds);
            Children.Add(viewport);
            AddRemovedLayers();
            AddPoreLayer();
            AddPathLayer();
            Children.Add(orientation);

            SizeChanged += delegate { UpdateCamera(); };
            MouseDown += BeginDrag;
            MouseMove += MoveMouse;
            MouseUp += EndDrag;
            LostMouseCapture += delegate { dragging = false; Cursor = null; };
            MouseWheel += delegate(object sender, MouseWheelEventArgs e)
            {
                zoom = Math.Max(.16, Math.Min(16, zoom * Math.Pow(1.14, e.Delta / 120.0)));
                UpdateCamera();
                e.Handled = true;
            };
            ResetView();
        }

        public void SetMesh(MeshData mesh) { SetMesh(mesh, null); }

        public void SetMesh(MeshData mesh, Spec spec)
        {
            SetMesh(mesh,spec,null);
        }

        public void SetMesh(MeshData mesh, Spec spec, Plate plate)
        {
            ShowMesh(PrepareMesh(mesh, spec, plate, CancellationToken.None));
        }

        internal sealed class Scene
        {
            public Vector3D Size;
            public Point3D Origin;
            public Model3D Specimen, Floor, Bounds;
            public RemovedScene Removed;
        }

        internal static Scene PrepareSource(Plate plate, CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            var extent = new Vector3D(plate.XMax-plate.XMin, plate.YMax-plate.YMin, plate.ZMax-plate.ZMin);
            var center = new Point3D(plate.XMin+extent.X/2, plate.YMin+extent.Y/2, plate.ZMin+extent.Z/2);
            double radius = Math.Max(.0001, extent.Length/2);
            Model3D source = plate.IsSolid
                ? BuildSourceShell(plate.BoundaryMesh, center, 140, token)
                : BuildPlateFrame(plate, center, radius);
            return new Scene {
                Size = extent, Origin = center, Specimen = source, Floor = BuildFloor(radius, -extent.Z/2 - radius*.027),
                Bounds = BuildFrame(extent, radius)
            };
        }

        internal void ShowMesh(Scene scene)
        {
            EndRemovedView();
            EndPathView();
            lastScene = scene;
            pickingMesh = null;
            ApplyScene(scene);
        }
        void ApplyScene(Scene scene)
        {
            if (scene == null)
            {
                specimen.Content = floor.Content = bounds.Content = boundsModel = null;
                return;
            }
            size = scene.Size;
            specimen.Content = scene.Specimen;
            floor.Content = scene.Floor;
            boundsModel = scene.Bounds;
            SetBoundsVisible(showBounds);
            target = new Point3D();
            UpdateCamera();
        }

        internal static Scene PrepareMesh(MeshData mesh, Spec spec, Plate plate, CancellationToken token)
        {
            if (mesh == null || mesh.Vertices == null || mesh.Vertices.Length == 0 || mesh.Indices == null || mesh.Indices.Length < 3)
                return null;
            V3 minimum = mesh.Vertices[0], maximum = minimum;
            if (spec != null)
            {
                minimum = new V3(spec.XMin, spec.YMin, spec.ZMin);
                maximum = new V3(spec.XMax, spec.YMax, spec.ZMax);
            }
            else foreach (V3 p in mesh.Vertices)
            {
                minimum.X = Math.Min(minimum.X, p.X);
                minimum.Y = Math.Min(minimum.Y, p.Y);
                minimum.Z = Math.Min(minimum.Z, p.Z);
                maximum.X = Math.Max(maximum.X, p.X);
                maximum.Y = Math.Max(maximum.Y, p.Y);
                maximum.Z = Math.Max(maximum.Z, p.Z);
            }
            var size = new Vector3D(maximum.X - minimum.X, maximum.Y - minimum.Y, maximum.Z - minimum.Z);
            double radius = Math.Max(.0001, size.Length / 2);
            var center = new Point3D(minimum.X + size.X / 2, minimum.Y + size.Y / 2, minimum.Z + size.Z / 2);
            var positions = new Point3DCollection(mesh.Vertices.Length);
            var planes = new byte[mesh.Vertices.Length];
            // Keep caps flat while allowing the continuous interior surface to shade smoothly.
            double epsilon = radius * 1e-7;
            for (int i = 0; i < mesh.Vertices.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                V3 p = mesh.Vertices[i];
                positions.Add(new Point3D(p.X - center.X, p.Y - center.Y, p.Z - center.Z));
                int mask = 0;
                if (p.X - minimum.X < epsilon) mask |= 1;
                if (maximum.X - p.X < epsilon) mask |= 2;
                if (p.Y - minimum.Y < epsilon) mask |= 4;
                if (maximum.Y - p.Y < epsilon) mask |= 8;
                if (p.Z - minimum.Z < epsilon) mask |= 16;
                if (maximum.Z - p.Z < epsilon) mask |= 32;
                planes[i] = (byte)mask;
            }
            var faces = new Int32Collection(mesh.Indices.Length);
            var capVertices = new Dictionary<long, int>();
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                int a = mesh.Indices[i], b = mesh.Indices[i + 1], c = mesh.Indices[i + 2];
                int face = planes[a] & planes[b] & planes[c];
                if (face == 0)
                {
                    faces.Add(a); faces.Add(b); faces.Add(c);
                }
                else
                {
                    faces.Add(CapIndex(a, face, positions, capVertices));
                    faces.Add(CapIndex(b, face, positions, capVertices));
                    faces.Add(CapIndex(c, face, positions, capVertices));
                }
            }
            var geometry = new MeshGeometry3D { Positions = positions, TriangleIndices = faces, Normals = SmoothNormals(positions, faces, token) };
            var material = new MaterialGroup();
            material.Children.Add(new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(132, 191, 177))));
            material.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(36, 44, 43)), 18));
            var model = new GeometryModel3D(geometry, material) { BackMaterial = material };
            model.Freeze();
            var scene = new Scene { Size = size, Origin = center, Specimen = model, Floor = BuildFloor(radius, -size.Z / 2 - radius * .027) };
            if (plate == null) scene.Bounds = BuildFrame(size, radius);
            else if (plate.IsSolid) scene.Bounds = BuildSourceShell(plate.BoundaryMesh, center, 35, token);
            else scene.Bounds = BuildPlateFrame(plate, center, radius);
            return scene;
        }

        private static int CapIndex(int index, int plane, Point3DCollection positions, Dictionary<long, int> cache)
        {
            long key = ((long)index << 6) | (uint)plane;
            int result;
            if (cache.TryGetValue(key, out result)) return result;
            result = positions.Count;
            positions.Add(positions[index]);
            cache.Add(key, result);
            return result;
        }

        private static Vector3DCollection SmoothNormals(Point3DCollection positions, Int32Collection faces, CancellationToken token)
        {
            var normals = new Vector3D[positions.Count];
            for (int i = 0; i < faces.Count; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                int a = faces[i], b = faces[i + 1], c = faces[i + 2];
                var area = Vector3D.CrossProduct(positions[b] - positions[a], positions[c] - positions[a]);
                normals[a] += area; normals[b] += area; normals[c] += area;
            }
            for (int i = 0; i < normals.Length; i++)
                if (normals[i].LengthSquared > 0) normals[i].Normalize();

            // Different-sized tetrahedra along an isosurface can otherwise produce streaks in grazing light.
            // This affects only lighting, leaving the geometry and STL vertices untouched.
            var sum = new Vector3D[positions.Count];
            for (int i = 0; i < faces.Count; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                int a = faces[i], b = faces[i + 1], c = faces[i + 2];
                Vector3D contribution = normals[a] + normals[b] + normals[c];
                sum[a] += contribution; sum[b] += contribution; sum[c] += contribution;
            }
            for (int i = 0; i < sum.Length; i++)
            {
                if (sum[i].LengthSquared > 0) sum[i].Normalize();
                else sum[i] = new Vector3D(0, 0, 1);
            }
            return new Vector3DCollection(sum);
        }

        private static GeometryModel3D EmissiveMesh(MeshGeometry3D geometry, byte r, byte g, byte b)
        {
            var material = new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(r, g, b)));
            var model = new GeometryModel3D(geometry, material) { BackMaterial = material };
            model.Freeze();
            return model;
        }

        private static Model3D BuildFloor(double radius, double z)
        {
            double raw = radius / 5;
            double power = Math.Pow(10, Math.Floor(Math.Log10(raw)));
            double ratio = raw / power;
            double step = (ratio <= 1.5 ? 1 : ratio <= 3.5 ? 2 : ratio <= 7.5 ? 5 : 10) * power;
            int n = Math.Max(3, (int)Math.Ceiling(radius * 1.55 / step));
            double edge = n * step, stroke = radius * .0017;
            var grid = new MeshGeometry3D();
            for (int i = -n; i <= n; i++)
            {
                double d = step * i;
                Quad(grid, new Point3D(-edge, d - stroke, z), new Point3D(edge, d - stroke, z),
                    new Point3D(edge, d + stroke, z), new Point3D(-edge, d + stroke, z));
                Quad(grid, new Point3D(d - stroke, -edge, z), new Point3D(d + stroke, -edge, z),
                    new Point3D(d + stroke, edge, z), new Point3D(d - stroke, edge, z));
            }
            return EmissiveMesh(grid, 32, 47, 56);
        }

        private static Model3D BuildFrame(Vector3D dimensions, double radius)
        {
            var wire = new MeshGeometry3D();
            var corners = new MeshGeometry3D();
            Vector3D half = dimensions * .5 + new Vector3D(1, 1, 1) * (radius * .003);
            double line = radius * .0008;
            for (int i = 0; i < 8; i++)
            {
                Point3D point = new Point3D((i & 1) == 0 ? -half.X : half.X,
                    (i & 2) == 0 ? -half.Y : half.Y, (i & 4) == 0 ? -half.Z : half.Z);
                for (int axis = 0; axis < 3; axis++)
                {
                    if ((i & (1 << axis)) != 0) continue;
                    var axisVector = new Vector3D(axis == 0 ? 1 : 0, axis == 1 ? 1 : 0, axis == 2 ? 1 : 0);
                    double length = (axis == 0 ? half.X : axis == 1 ? half.Y : half.Z) * 2;
                    double tip = Math.Min(length / 5, radius * .075);
                    Point3D end = point + axisVector * length;
                    DrawRod(wire, point + axisVector * tip, end - axisVector * tip, axis, line);
                    DrawRod(corners, point, point + axisVector * tip, axis, line * 1.8);
                    DrawRod(corners, end - axisVector * tip, end, axis, line * 1.8);
                }
            }
            var frame = new Model3DGroup();
            frame.Children.Add(EmissiveMesh(wire, 66, 91, 94));
            frame.Children.Add(EmissiveMesh(corners, 103, 148, 143));
            frame.Freeze();
            return frame;
        }

        private static Model3D BuildPlateFrame(Plate plate, Point3D center, double radius)
        {
            var mesh = new MeshGeometry3D();
            var points = plate.Outline;
            double line = radius * .0014;
            double top = plate.ZMax - center.Z + line;
            double bottom = plate.ZMin - center.Z - line;
            for (int i = 0; i < points.Length; i++)
            {
                var a = points[i];
                var b = points[(i+1) % points.Length];
                var normal = new Vector3D(a.Y-b.Y,b.X-a.X,0);
                normal.Normalize();
                normal *= line;
                var vertical = new Vector3D(0,0,line);
                foreach (double z in new[] {bottom, top})
                {
                    var from = new Point3D(a.X-center.X,a.Y-center.Y,z);
                    var to = new Point3D(b.X-center.X,b.Y-center.Y,z);
                    Quad(mesh,from-normal,to-normal,to+normal,from+normal);
                    Quad(mesh,from-vertical,to-vertical,to+vertical,from+vertical);
                }
                DrawRod(mesh,new Point3D(a.X-center.X,a.Y-center.Y,bottom),
                    new Point3D(a.X-center.X,a.Y-center.Y,top),2,line);
            }
            return EmissiveMesh(mesh, 91, 139, 135);
        }

        private static GeometryModel3D BuildSourceShell(MeshData boundary, Point3D center, byte opacity, CancellationToken token)
        {
            var positions = new Point3DCollection(boundary.Vertices.Length);
            for (int i = 0; i < boundary.Vertices.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                var vertex = boundary.Vertices[i];
                positions.Add(new Point3D(vertex.X - center.X, vertex.Y - center.Y, vertex.Z - center.Z));
            }
            var geometry = new MeshGeometry3D {
                Positions = positions, TriangleIndices = new Int32Collection(boundary.Indices)
            };
            var material = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(opacity, 233, 187, 109)));
            var shell = new GeometryModel3D(geometry, material) { BackMaterial = material };
            shell.Freeze();
            return shell;
        }

        private static void DrawRod(MeshGeometry3D mesh, Point3D a, Point3D b, int axis, double line)
        {
            // Crossed ribbons stay visible as the camera moves around an edge.
            var u = axis == 0 ? new Vector3D(0, line, 0) : new Vector3D(line, 0, 0);
            var v = axis == 2 ? new Vector3D(0, line, 0) : new Vector3D(0, 0, line);
            Quad(mesh, a - u, b - u, b + u, a + u);
            Quad(mesh, a - v, b - v, b + v, a + v);
        }

        private static void Quad(MeshGeometry3D mesh, Point3D a, Point3D b, Point3D c, Point3D d)
        {
            int i = mesh.Positions.Count;
            mesh.Positions.Add(a); mesh.Positions.Add(b); mesh.Positions.Add(c); mesh.Positions.Add(d);
            mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 1); mesh.TriangleIndices.Add(i + 2);
            mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 2); mesh.TriangleIndices.Add(i + 3);
        }

        public void SetBoundsVisible(bool visible)
        {
            showBounds = visible;
            bounds.Content = visible ? boundsModel : null;
        }

        public void ResetView() { SetView("iso"); }

        public void SetView(string view)
        {
            yaw = view == "front" || view == "top" ? -90 : -54;
            pitch = view == "front" ? 0 : view == "top" ? 90 : 30;
            fitYaw = yaw;
            fitPitch = pitch;
            target = pathFocus ? pathCenter : removedFocus && selectedRemoved != null ? selectedRemoved.Center : new Point3D();
            zoom = 1;
            UpdateCamera();
        }

        private static void Axes(double azimuth, double elevation, out Vector3D outward, out Vector3D right, out Vector3D up)
        {
            double x = Math.Cos(azimuth * Radians), y = Math.Sin(azimuth * Radians);
            double c = Math.Cos(elevation * Radians), s = Math.Sin(elevation * Radians);
            outward = new Vector3D(x * c, y * c, s);
            right = new Vector3D(-y, x, 0);
            up = new Vector3D(-x * s, -y * s, c);
        }

        private static double Span(Vector3D dimensions, Vector3D axis)
        {
            return Math.Abs(axis.X) * dimensions.X + Math.Abs(axis.Y) * dimensions.Y + Math.Abs(axis.Z) * dimensions.Z;
        }

        private void UpdateCamera()
        {
            double ratio = ActualWidth > 0 && ActualHeight > 0 ? ActualWidth / ActualHeight : 1.4;
            Vector3D direction, right, up;
            Axes(fitYaw, fitPitch, out direction, out right, out up);
            Vector3D framed = removedFocus && selectedRemoved != null ? selectedRemoved.Extent : size;
            double width = Math.Max(1e-9, Math.Max(Span(framed,right), Span(framed,up) * ratio)) * (removedFocus ? 2.4 : 1.35);
            if (pathFocus) width=pathFocusWidth*Math.Max(1,ratio);
            Axes(yaw, pitch, out direction, out right, out up);
            double radius = Math.Max(.001, size.Length / 2);
            camera.Position = target + direction * (radius * 6);
            camera.LookDirection = -direction;
            camera.UpDirection = up;
            camera.Width = width / zoom;
            camera.NearPlaneDistance = radius * .01;
            camera.FarPlaneDistance = radius * 14;
            orientation.SetAxes(right, up, direction);
            if (removedMarkers != null) removedMarkers.InvalidateVisual();
            if (pathMarks != null && pathMarks.IsVisible) pathMarks.InvalidateVisual();
            if (porePlanes != null && porePlanes.IsVisible) porePlanes.InvalidateVisual();
            if (pickingPore && PoreViewChanged!=null) PoreViewChanged();
            if (ViewChanged != null) ViewChanged();
        }

        private sealed class OrientationGuide : FrameworkElement
        {
            private readonly Brush plate = new SolidColorBrush(Color.FromArgb(222, 17, 30, 38));
            private readonly Pen outline = new Pen(new SolidColorBrush(Color.FromRgb(54, 72, 79)), 1);
            private readonly Pen[] pens = new Pen[3];
            private readonly FormattedText[] labels = new FormattedText[3];
            private Vector3D right, up, depth;

            public OrientationGuide()
            {
                Width = Height = 80;
                HorizontalAlignment = HorizontalAlignment.Right;
                VerticalAlignment = VerticalAlignment.Bottom;
                Margin = new Thickness(0, 0, 10, 10);
                IsHitTestVisible = false;
                var colors = new[] { Color.FromRgb(237, 150, 133), Color.FromRgb(142, 210, 164), Color.FromRgb(140, 187, 240) };
                var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
                for (int i = 0; i < 3; i++)
                {
                    var brush = new SolidColorBrush(colors[i]);
                    pens[i] = new Pen(brush, 1.6);
                    pens[i].Freeze();
                    labels[i] = new FormattedText("XYZ"[i].ToString(), CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight, face, 10.5, brush, 1.0);
                }
            }

            public void SetAxes(Vector3D cameraRight, Vector3D cameraUp, Vector3D cameraDepth)
            {
                if (right == cameraRight && up == cameraUp) return;
                right = cameraRight;
                up = cameraUp;
                depth = cameraDepth;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawing)
            {
                var center = new Point(40, 40);
                drawing.DrawEllipse(plate, outline, center, 38, 38);
                var end = new[] { center + new Vector(right.X, -up.X) * 26,
                    center + new Vector(right.Y, -up.Y) * 26, center + new Vector(right.Z, -up.Z) * 26 };
                var order = new[] { 0, 1, 2 };
                Array.Sort(new[] { depth.X, depth.Y, depth.Z }, order);
                double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                foreach (int i in order) drawing.DrawLine(pens[i], center, end[i]);
                foreach (int i in order)
                {
                    drawing.DrawEllipse(plate, pens[i], end[i], 7.3, 7.3);
                    if (labels[i].PixelsPerDip != dpi) labels[i].PixelsPerDip = dpi;
                    drawing.DrawText(labels[i], new Point(end[i].X - labels[i].Width / 2, end[i].Y - labels[i].Height / 2));
                }
            }
        }

        private void BeginDrag(object sender, MouseButtonEventArgs e)
        {
            if (dragging || (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle && e.ChangedButton != MouseButton.Right)) return;
            if (pickingMesh == null && !pickingPore && e.ChangedButton == MouseButton.Left && e.ClickCount == 2)
            {
                ResetView();
                e.Handled = true;
                return;
            }
            panning = e.ChangedButton != MouseButton.Left || (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
            lastMouse = e.GetPosition(this);
            pickStart = lastMouse;
            maybePick = (pickingMesh != null || pickingPore) && !panning;
            dragging = CaptureMouse();
            Cursor = panning ? Cursors.ScrollAll : Cursors.Hand;
            e.Handled = true;
        }

        private void MoveMouse(object sender, MouseEventArgs e)
        {
            if (!dragging) return;
            Point current = e.GetPosition(this);
            if (maybePick)
            {
                if (Math.Abs(current.X-pickStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(current.Y-pickStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                maybePick = false;
            }
            Vector delta = current - lastMouse;
            lastMouse = current;
            if (panning)
            {
                Vector3D direction, right, up;
                Axes(yaw, pitch, out direction, out right, out up);
                double scale = camera.Width / Math.Max(1, ActualWidth);
                target += (-right * delta.X + up * delta.Y) * scale;
            }
            else
            {
                yaw = (yaw - delta.X * .45) % 360;
                pitch = Math.Max(-89.9, Math.Min(89.9, pitch + delta.Y * .35));
            }
            UpdateCamera();
            e.Handled = true;
        }

        private void EndDrag(object sender, MouseButtonEventArgs e)
        {
            if (!dragging) return;
            bool pick = maybePick && e.ChangedButton == MouseButton.Left;
            maybePick = false;
            dragging = false;
            ReleaseMouseCapture();
            Cursor = null;
            e.Handled = true;
            if (pick)
            {
                if (pickingPore) PickPoreAt(e.GetPosition(this));
                else PickAt(e.GetPosition(this));
            }
        }
    }
}
