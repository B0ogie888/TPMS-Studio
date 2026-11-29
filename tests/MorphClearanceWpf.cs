using System;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    [DataContract]
    sealed class PathMeasurements
    {
        [DataMember] public string export_sha256 = ConnectedFile;
        [DataMember] public string axis = "Z";
        [DataMember] public double from_mm, to_mm, path_step_mm, lower_diameter_mm, upper_diameter_mm;
        [DataMember] public double global_step_mm, upper_step_mm, sampled_path_diameter_mm;
        [DataMember] public double[] bottleneck_mm, near_surface_mm;
        [DataMember] public double? excluded_diameter_mm;
        [DataMember] public double pass_seconds, fail_seconds;
        [DataMember] public bool largest_first, used_csv;
    }

    static double[] Coordinates(V3 p) { return new[] { p.X, p.Y, p.Z }; }

    static void RecordPath(string directory, MorphClearanceResult result, MorphClearanceResult fine, double upper,
                           double excluded, double passSeconds, double failSeconds, bool largestFirst)
    {
        if (directory == null) return;
        var format = CultureInfo.InvariantCulture;
        using (var file = new StreamWriter(Path.Combine(directory,"material-path.csv"),false,new UTF8Encoding(false)))
        {
            file.WriteLine("x_mm,y_mm,z_mm");
            foreach (var p in result.Path)
                file.WriteLine(string.Format(format,"{0:R},{1:R},{2:R}",p.X,p.Y,p.Z));
        }
        var data = new PathMeasurements { from_mm=result.FromMm, to_mm=result.ToMm, path_step_mm=result.StepMm,
            lower_diameter_mm=result.LowerDiameterMm, upper_diameter_mm=upper,
            excluded_diameter_mm=double.IsInfinity(excluded) ? (double?)null : excluded,
            pass_seconds=passSeconds, fail_seconds=failSeconds, largest_first=largestFirst, used_csv=false,
            global_step_mm=fine.StepMm, upper_step_mm=fine.UpperStepMm, sampled_path_diameter_mm=result.PathDiameterMm,
            bottleneck_mm=Coordinates(result.Bottleneck), near_surface_mm=Coordinates(result.NearestSurface) };
        using (var json = File.Create(Path.Combine(directory,"material-clearance.json")))
            new DataContractJsonSerializer(typeof(PathMeasurements)).WriteObject(json,data);
    }

    static async Task<double> CheckRequestedDiameter(Studio ui, double diameter, string expectedVerdict)
    {
        Control<TextBox>(ui, "PathDiameter").Text = diameter.ToString("R", CultureInfo.InvariantCulture);
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Click(ui, "PathRun");
        await Until(() => Field<object>(ui, "pathWork") == null, "Diameter check timed out.", 12);
        var verdict = Control<TextBlock>(ui, "PathVerdict").Text;
        Require(verdict.StartsWith(expectedVerdict), "Diameter " + diameter + " returned " + verdict +
                ". " + Control<TextBlock>(ui, "PathProgress").Text);
        return timer.Elapsed.TotalSeconds;
    }

    static async Task CheckClearance(string[] args)
    {
        bool largestFirst = Array.IndexOf(args, "--largest-first") >= 0;
        string artifacts = args.Length > 3 && args[3] != "--largest-first" ? args[3] : null;
        string project = args[0], scratch = args[2];
        Require(Directory.GetFiles(scratch, "*.csv", SearchOption.AllDirectories).Length == 0,
                "The isolated project or app has access to a route fixture.");
        var ui = new Studio(project);
        var window = ui.Window;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.Width = 1340;
        window.Height = 850;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Show();
        try
        {
            var open = Control<Button>(ui, "PathOpen");
            await Until(() => open.IsVisible && open.IsEnabled && Control<Button>(ui, "ExportButton").IsEnabled,
                        "Did not build the isolated sleeve project.");
            Click(ui, "PathOpen");
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            const double passes = .3977, fails = .4;
            double passSeconds = 0, failSeconds = 0;
            var requested = largestFirst ? new[] {fails, passes} : new[] {passes, fails};
            foreach (double d in requested)
            {
                if (d == passes) passSeconds = await CheckRequestedDiameter(ui, d, "Диаметр проходит");
                else failSeconds = await CheckRequestedDiameter(ui, d, "Диаметр слишком велик");
                Console.WriteLine("Interface verdict for {0:R} mm: {1}", d, Control<TextBlock>(ui,"PathVerdict").Text);
            }
            var result = Field<MorphClearanceResult>(ui,"pathResult");
            var best = Field<MorphClearanceResult>(ui,"pathWitness");
            double upper = Field<double>(ui,"pathUpperMm");
            double excluded = Field<double>(ui,"pathExcludedMm");
            Require(best != null && best.LowerDiameterMm >= passes && best.Path.Length >= 2, "Missing 0.3977 mm path.");
            Require(best.LowerDiameterMm <= upper && best.LowerDiameterMm < excluded &&
                    (excluded <= fails || upper < fails), "Could not exclude exactly 0.4 mm.");
            Require(Math.Abs(best.Path[0].Z - 2.5) < 1e-8 && Math.Abs(best.Path[best.Path.Length-1].Z - 9.5) < 1e-8,
                    "Automatic route does not reach both plateau planes.");
            var diameter = Control<TextBox>(ui,"PathDiameter");
            var verdict = Control<TextBlock>(ui,"PathVerdict");
            diameter.Text = "0,4";
            Require(verdict.Text.StartsWith("Диаметр слишком велик"), "Lost the exclusion after a threshold change.");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"excluded-diameter");
            diameter.Text = ((best.LowerDiameterMm + Math.Min(upper, excluded)) / 2).ToString("R",CultureInfo.InvariantCulture);
            Require(verdict.Text.StartsWith("Недостаточно точности"), "An unverified intermediate threshold received a verdict.");
            diameter.Text = "0,3977";
            Require(verdict.Text.StartsWith("Диаметр проходит"), "Lost the path after excluding a larger diameter.");
            var preview = (Preview)Control<ContentControl>(ui,"ViewportHost").Content;
            var overlay = Field<ModelVisual3D>(preview,"pathOverlay");
            var show = Control<CheckBox>(ui,"PathShow");
            show.IsChecked = false;
            Require(!ViewOf(overlay).IsVisible, "Unchecking the path left its overlay visible.");
            show.IsChecked = true;
            Require(ViewOf(overlay).IsVisible && overlay.Content != null, "The automatic path is missing from the scene.");
            Click(ui,"PathOverview");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"material-path");
            var camera = (OrthographicCamera)ViewOf(overlay).Camera;
            double overallWidth = camera.Width;
            Click(ui,"PathFocus");
            await Dispatcher.Yield(DispatcherPriority.Render);
            var spec = ProjectFile.Read(project).ToSpec();
            var b = best.Bottleneck;
            var position = new Point3D(b.X - (spec.XMin + spec.XMax)/2, b.Y - (spec.YMin + spec.YMax)/2,
                                       b.Z - (spec.ZMin + spec.ZMax)/2);
            double miss = Vector3D.CrossProduct(camera.LookDirection, position - camera.Position).Length / camera.LookDirection.Length;
            Require(camera.Width < overallWidth && miss < 1e-5, "Camera missed the automatic route bottleneck.");
            Snapshot(ui,artifacts,"material-neck");
            CheckExport(ui,Path.Combine(scratch,"selected.stl"));
            RecordPath(artifacts,best,result,upper,excluded,passSeconds,failSeconds,largestFirst);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Automatic WPF path: D >= {0:R}, U = {1:R}, exclusion = {2:R} mm; neck ({3:R}, {4:R}, {5:R}); {6} vertices; 0.3977 in {7:F1}s, 0.4000 in {8:F1}s; unchanged STL.",
                best.LowerDiameterMm,upper,excluded,b.X,b.Y,b.Z,best.Path.Length,passSeconds,failSeconds));
            diameter.Text = ((best.LowerDiameterMm + Math.Min(upper, excluded)) / 2).ToString("R",CultureInfo.InvariantCulture);
            Click(ui,"PathRun");
            Click(ui,"PathCancel");
            diameter.Text = "0,4";
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Require(Field<object>(ui,"pathWork") == null && ReferenceEquals(result,Field<MorphClearanceResult>(ui,"pathResult")) &&
                    verdict.Text.StartsWith("Диаметр слишком велик"), "Cancelled work replaced the previous proof.");
            Click(ui,"PathClose");
            Require(overlay.Content == null || !ViewOf(overlay).IsVisible, "Closing left a stale overlay visible.");
            Click(ui,"RemovedOpen");
            Require(Control<ListBox>(ui,"RemovedList").Items.Count == 20, "The removed-body inspector changed.");
            Click(ui,"RemovedClose");
            Control<CheckBox>(ui,"MorphConnectedOnly").IsChecked = false;
            Require(!open.IsVisible && Field<MorphClearanceResult>(ui,"pathResult") == null,
                    "Editing the model retained a clearance result.");
        }
        finally { window.Hide(); }
    }
}
