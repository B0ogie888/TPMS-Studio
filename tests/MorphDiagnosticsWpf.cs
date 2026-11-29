using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using TpmsStudio;

// The reference CSV uses measure_morph_components.py's independent CGAL component audit.
// G01 is the retained material, including its 14 branches attached through the plateaus.
// G02..G21 are the twenty globals in the detached-only beta.9 STL (SHA-256 261c65521561937ea767a7cdc28b3120dfb3f125888ef21b94314f6a35116d13).
internal static partial class MorphDiagnosticsWpf
{
    const string AllDetachedGeometry = "933adf960baebe4081baa2a3f9aa17328c9beb0977d2e22f698bcd000cfa6279";
    const string ConnectedFile = "2da4e2b74c51b06d86bffafc822f8bece68c4729790f929d0b12c9925304b10b";
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    static T Control<T>(Studio ui, string name) where T : FrameworkElement
    {
        T value = ui.Window.FindName(name) as T;
        if (value == null) throw new InvalidDataException("Missing WPF control " + name);
        return value;
    }

    static void Click(Studio ui, string name)
    {
        var button = Control<Button>(ui, name);
        Require(button.IsVisible && button.IsEnabled, "Cannot invoke " + name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    static T Field<T>(object owner, string name)
    {
        return (T)owner.GetType().GetField(name, Private).GetValue(owner);
    }

    static Viewport3D ViewOf(ModelVisual3D model)
    {
        for (DependencyObject node = model; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is Viewport3D) return (Viewport3D)node;
        throw new InvalidDataException("ModelVisual3D is not attached to a viewport.");
    }

    static int CompareBytes(byte[] a, int p, byte[] b, int q, int count)
    {
        for (int i = 0; i < count; i++)
            if (a[p+i] != b[q+i]) return a[p+i].CompareTo(b[q+i]);
        return 0;
    }

    static void SortPair(byte[] triangle, int a, int b)
    {
        if (CompareBytes(triangle, a, triangle, b, 12) <= 0) return;
        for (int i = 0; i < 12; i++)
        {
            byte t = triangle[a+i]; triangle[a+i] = triangle[b+i]; triangle[b+i] = t;
        }
    }

    sealed class SceneTriangles
    {
        readonly List<byte[]> triangles = new List<byte[]>();
        readonly Vector3D sourceOrigin;
        internal Rect3D WorldBounds = Rect3D.Empty;
        internal int Count { get { return triangles.Count; } }

        internal SceneTriangles(ModelVisual3D root, Vector3D origin)
        {
            sourceOrigin = origin;
            Matrix3D ancestors = Matrix3D.Identity;
            for (DependencyObject p = VisualTreeHelper.GetParent(root); p is ModelVisual3D; p = VisualTreeHelper.GetParent(p))
                ancestors.Append(((ModelVisual3D)p).Transform.Value);
            VisitVisual(root, ancestors);
        }

        void VisitVisual(ModelVisual3D visual, Matrix3D parent)
        {
            Matrix3D world = visual.Transform.Value; world.Append(parent);
            if (visual.Content != null) VisitModel(visual.Content, world);
            foreach (Visual3D child in visual.Children) VisitVisual((ModelVisual3D)child, world);
        }

        void VisitModel(Model3D model, Matrix3D parent)
        {
            Matrix3D world = model.Transform.Value; world.Append(parent);
            var group = model as Model3DGroup;
            if (group != null)
            {
                foreach (var child in group.Children) VisitModel(child, world);
                return;
            }
            var part = model as GeometryModel3D;
            if (part == null) return;
            var mesh = part.Geometry as MeshGeometry3D;
            Require(mesh != null && part.Material != null, "Displayed part has no triangle geometry or material.");
            var coordinates = new byte[mesh.Positions.Count][];
            for (int i = 0; i < mesh.Positions.Count; i++)
            {
                Point3D p = world.Transform(mesh.Positions[i]) + sourceOrigin;
                var xyz = new byte[12];
                Buffer.BlockCopy(BitConverter.GetBytes((float)p.X), 0, xyz, 0, 4);
                Buffer.BlockCopy(BitConverter.GetBytes((float)p.Y), 0, xyz, 4, 4);
                Buffer.BlockCopy(BitConverter.GetBytes((float)p.Z), 0, xyz, 8, 4);
                coordinates[i] = xyz;
            }
            var indices = mesh.TriangleIndices;
            for (int i = 0; i < indices.Count; i += 3)
            {
                var triangle = new byte[36];
                for (int j = 0; j < 3; j++)
                {
                    int ix = indices[i+j];
                    Buffer.BlockCopy(coordinates[ix], 0, triangle, 12*j, 12);
                    WorldBounds.Union(world.Transform(mesh.Positions[ix]) + sourceOrigin);
                }
                SortPair(triangle,0,12); SortPair(triangle,12,24); SortPair(triangle,0,12);
                triangles.Add(triangle);
            }
        }

        internal void Check(int facets, string expected, string label)
        {
            Require(Count == facets, label + ": expected " + facets + " displayed faces, found " + Count);
            triangles.Sort((a,b) => CompareBytes(a,0,b,0,36));
            using (var hash = SHA256.Create())
            {
                foreach (byte[] t in triangles) hash.TransformBlock(t,0,t.Length,t,0);
                hash.TransformFinalBlock(new byte[0],0,0);
                string actual = Hex(hash.Hash);
                Require(actual == expected, label + ": incorrect displayed triangle coordinates (" + actual + ")");
            }
        }
    }

    static string Hex(byte[] bytes) { return BitConverter.ToString(bytes).Replace("-","").ToLowerInvariant(); }

    static string ExportDigest(Studio ui, string path)
    {
        Require(Control<Button>(ui,"ExportButton").IsEnabled,"Selection disabled the export button.");
        var method = typeof(Studio).GetMethod("ExportTo",Private);
        Require(method != null && (bool)method.Invoke(ui,new object[] { path }), "Studio.ExportTo did not write the current model.");
        using (var input = File.OpenRead(path))
        using (var hash = SHA256.Create())
            return Hex(hash.ComputeHash(input));
    }

    static void CheckExport(Studio ui, string path)
    {
        Require(ExportDigest(ui,path) == ConnectedFile, "Selection changed the binary export.");
    }

    static T ItemValue<T>(object item, string name)
    {
        return (T)item.GetType().GetProperty(name).GetValue(item,null);
    }

    static void Snapshot(Studio ui, string directory, string name)
    {
        if (directory == null) return;
        var root = (FrameworkElement)ui.Window.Content;
        root.UpdateLayout();
        var image = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth),(int)Math.Ceiling(root.ActualHeight),96,96,PixelFormats.Pbgra32);
        image.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using (var output = File.Create(Path.Combine(directory,name + ".png"))) encoder.Save(output);
    }

    static async Task Until(Func<bool> condition, string message, int minutes = 3)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed.TotalMinutes >= minutes) throw new TimeoutException(message);
            await Task.Delay(50);
        }
    }

    static async Task Check(string[] args)
    {
        string project = args[0], scratch = args[2], artifacts = args.Length > 3 ? args[3] : null;
        var golden = File.ReadAllLines(args[1]).Skip(1).Select(s => s.Split(',')).ToArray();
        Require(golden.Length == 21, "Incomplete beta.9 inventory.");
        var spec = ProjectFile.Read(project).ToSpec();
        // Use the independent project coordinates, never the renderer's own scene origin.
        var origin = new Vector3D((spec.XMin+spec.XMax)/2,(spec.YMin+spec.YMax)/2,(spec.ZMin+spec.ZMax)/2);
        var ui = new Studio(project);
        var window = ui.Window;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Show();
        try
        {
            var open = Control<Button>(ui,"RemovedOpen");
            await Until(() => open.IsVisible && open.IsEnabled && Control<Button>(ui,"ExportButton").IsEnabled,
                        "The reference project did not finish building its diagnostics.");
            var preview = (Preview)Control<ContentControl>(ui,"ViewportHost").Content;
            var specimen = Field<ModelVisual3D>(preview,"specimen");
            var mainView = ViewOf(specimen);
            Require(mainView.IsVisible,"The retained specimen is not displayed.");
            new SceneTriangles(specimen,origin).Check(int.Parse(golden[0][1]),golden[0][2],"Retained G01 with 14 branches");
            CheckExport(ui,Path.Combine(scratch,"before.stl"));
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var camera = (OrthographicCamera)mainView.Camera;
            var homePosition = camera.Position; double homeWidth = camera.Width;
            Click(ui,"RemovedOpen");
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);
            var list = Control<ListBox>(ui,"RemovedList");
            var overlay = Field<ModelVisual3D>(preview,"removedOverlay");
            var view = ViewOf(overlay);
            Require(view.IsVisible && view.Opacity > 0 && ReferenceEquals(view.Camera,camera),
                    "Excluded meshes must be visible in the same camera coordinates as the retained specimen.");
            Require(list.IsVisible && list.Items.Count == 20, "Expected twenty excluded-body rows.");
            new SceneTriangles(overlay,origin).Check(2112,AllDetachedGeometry,"All excluded bodies on open");
            Require(view.ActualWidth == mainView.ActualWidth && view.ActualHeight == mainView.ActualHeight &&
                    view.TranslatePoint(new Point(),preview) == mainView.TranslatePoint(new Point(),preview),
                    "The diagnostic viewport is offset or scaled relative to the specimen viewport.");
            for (int i = 0; i < list.Items.Count; i++)
            {
                list.SelectedIndex = i;
                list.ScrollIntoView(list.SelectedItem);
                list.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.Render);
                string[] row = golden[i+1];
                var listRow = list.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                Require(listRow != null && listRow.IsSelected && listRow.IsVisible, "Selected row is not attached to the visible list.");
                var item = list.SelectedItem;
                Require(ItemValue<int>(item,"Id") == i+1 && ItemValue<int>(item,"TriangleCount") == int.Parse(row[1]),
                        "The row ID or facet count differs from the independent inventory.");
                double volume = double.Parse(row[3],CultureInfo.InvariantCulture);
                Require(Math.Abs(ItemValue<double>(item,"VolumeMm3")-volume) <= Math.Max(1e-13,volume*1e-7),
                        "The row volume differs from the independent STL measurement.");
                var selected = new SceneTriangles(overlay,origin);
                selected.Check(int.Parse(row[1]),row[2],"Selected row " + (i+1) + " / " + row[0]);
                Console.WriteLine("Row {0:D2} -> {1}: {2} displayed triangles, exact reference geometry",i+1,row[0],selected.Count);
                if (i == 0) CheckExport(ui,Path.Combine(scratch,"selected.stl"));
                if (i == list.Items.Count-1)
                {
                    Click(ui,"RemovedFocus");
                    await Dispatcher.Yield(DispatcherPriority.Render);
                    Require(camera.Width < homeWidth, "Focus did not zoom in on the selected island.");
                    var b = selected.WorldBounds;
                    var mid = new Point3D(b.X+b.SizeX/2,b.Y+b.SizeY/2,b.Z+b.SizeZ/2)-origin;
                    var look = camera.LookDirection;
                    var offset = mid-camera.Position;
                    Require(Vector3D.CrossProduct(offset,look).Length/look.Length < 1e-5,
                            "Focus aimed away from the selected island.");
                    Click(ui,"RemovedOverview");
                }
            }
            Click(ui,"RemovedAll");
            await Dispatcher.Yield(DispatcherPriority.Render);
            new SceneTriangles(overlay,origin).Check(2112,AllDetachedGeometry,"Show all after individual selections");
            new SceneTriangles(specimen,origin).Check(int.Parse(golden[0][1]),golden[0][2],"Retained material during diagnostics");
            CheckExport(ui,Path.Combine(scratch,"all.stl"));
            Click(ui,"RemovedClose");
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require((camera.Position-homePosition).Length < 1e-7 && Math.Abs(camera.Width-homeWidth) < 1e-7,
                    string.Format(CultureInfo.InvariantCulture,
                        "Closing the inspector did not restore the camera: positions {0} -> {1}, widths {2} -> {3}.",
                        homePosition,camera.Position,homeWidth,camera.Width));
            Require(!view.IsVisible || overlay.Content == null,"Closing the inspector left excluded geometry visible.");
            var connected = Control<CheckBox>(ui,"MorphConnectedOnly");
            connected.IsChecked = false;
            Require(!open.IsVisible && list.Items.Count == 0 && overlay.Content == null &&
                    !Control<Button>(ui,"ExportButton").IsEnabled, "Editing the morph kept stale diagnostics or export.");
            connected.IsChecked = true;
            Click(ui,"BuildButton");
            await Until(() => open.IsVisible && open.IsEnabled && Control<Button>(ui,"ExportButton").IsEnabled,
                        "Rebuilding after an edit did not restore diagnostics.");
            Click(ui,"RemovedOpen");
            new SceneTriangles(overlay,origin).Check(2112,AllDetachedGeometry,"All bodies after rebuild");
            Snapshot(ui,artifacts,"all-20");
            list.SelectedIndex = list.Items.Count-1;
            list.ScrollIntoView(list.SelectedItem);
            await Dispatcher.Yield(DispatcherPriority.Render);
            Click(ui,"RemovedFocus");
            Snapshot(ui,artifacts,"smallest-focused");
            var load = typeof(Studio).GetMethod("LoadFileAsync",Private);
            string next = Path.Combine(Path.GetDirectoryName(project),"gyroid-diamond.tpms.json");
            Require(await (Task<bool>)load.Invoke(ui,new object[] { next,null }),"Second project did not open.");
            Require(list.Items.Count == 0 && !open.IsVisible && (!view.IsVisible || overlay.Content == null),
                    "Changing project left old rows or excluded geometry in the scene.");
            Require(!Control<Button>(ui,"ExportButton").IsEnabled,"Stale mesh remained exportable in the new project.");
            Console.WriteLine("All 20 islands, retained G01 including 14 branches, camera, three byte-identical exports, edit, rebuild and project reset passed.");
        }
        finally { window.Hide(); }
    }

    [STAThread]
    static int Main(string[] args)
    {
        // A hosted Windows agent may have no GPU or active desktop session.
        if (!Environment.UserInteractive || Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true")
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int exit = 0;
        app.Dispatcher.BeginInvoke(new Action(async delegate {
            try
            {
#if CHECK_CLEARANCE
                await CheckClearance(args);
#elif CHECK_BRIDGE_BAND
                await CheckBridgeBand(args);
#elif CHECK_PORE_ROUTE
                await CheckPoreRoute(args);
#elif CHECK_REFINEMENT
                await CheckLocalRefinement(args);
#elif CHECK_ONBOARDING
                await CheckOnboarding(args);
#elif CHECK_GYROID_ROUND_TRIP
                await CheckGyroidRoundTrip(args);
#elif CHECK_CURA_SLEEVES
                await CheckCuraSleeves(args);
#elif CHECK_ADVISOR
                await CheckAdvisor(args);
#elif CHECK_FAMILY_COMPARISON
                await CheckFamilyComparison(args);
#elif CHECK_SINGLE_BODY
                await CheckSingleBodyFit(args);
#else
                await Check(args);
#endif
            }
            catch (Exception e) { Console.Error.WriteLine(e); exit = 1; }
            finally { app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
        }));
        Dispatcher.Run();
        return exit;
    }
}
