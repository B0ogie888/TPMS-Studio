using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task FinishSingleBodyBuild(Studio ui)
    {
        await Until(() => Field<object>(ui,"job") == null && Field<object>(ui,"importJob") == null,
            "The editor did not finish building the specimen.",12);
        Require(Control<Button>(ui,"ExportButton").IsEnabled,"No exportable mesh: " + Control<TextBlock>(ui,"Status").Text);
    }

    static async Task CheckSingleBodyFit(string[] args)
    {
        string artifacts = args.Length > 3 ? args[3] : null;
        string projectPath = Path.Combine(args[2],"i2-y-single-body-sleeve.tpms.json");
        string export = Path.Combine(artifacts ?? args[2],"I2Y-single-body-70.stl");
        string replayExport = Path.Combine(args[2],"reopened-single-body.stl");
        string fullExport = Path.Combine(artifacts ?? args[2],"I2Y-editor-four-bodies.stl");
        string largestExport = Path.Combine(artifacts ?? args[2],"I2Y-editor-largest.stl");
        var host = Plate.ReadStl(Path.Combine(Path.GetDirectoryName(args[0]),"tapered-sleeve.stl"));
        var spec = new Spec {Kind=SurfaceKind.I2Y, Period=8, Thickness=1, Samples=24,
            XMin=host.XMin, XMax=host.XMax, YMin=host.YMin, YMax=host.YMax, ZMin=host.ZMin, ZMax=host.ZMax};
        var seed = ProjectFile.FromSpec(spec,false,host,"tapered-sleeve.stl",Catalog.Mechanics,70);
        seed.Save(projectPath);
        var ui = new Studio(projectPath);
        var window = ui.Window;
        window.ShowInTaskbar = false; window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Width = 1240; window.Height = 860;
        window.Show();
        try
        {
            var ready = Control<Button>(ui,"ExportButton");
            await Until(() => ready.IsEnabled,"Startup porosity project did not build.");
            var mode = Control<CheckBox>(ui,"SingleBodyMode");
            Require(mode.IsVisible && mode.IsChecked != true,"Legacy project enabled single-body fitting.");
            var count = Control<TextBlock>(ui,"BodyCountStat");
            Require(count.IsVisible && count.Text=="4","The editor did not identify four material bodies: "+count.Text);
            Snapshot(ui,artifacts,"editor-four-bodies");
            string fullHash = ExportDigest(ui,fullExport);
            Click(ui,"EditorLargestOpen");
            await Until(() => Control<Button>(ui,"EditorLargestExport").IsEnabled,"Largest-body preview did not finish.");
            Require(Control<ContentControl>(ui,"EditorLargestViewport").Content is Preview &&
                Control<TextBlock>(ui,"EditorLargestMeasures").Text.StartsWith("1 тело"),"No one-body 3D result.");
            Snapshot(ui,artifacts,"editor-largest-body");
            var exportLargest = typeof(Studio).GetMethod("ExportEditorLargestTo",Private);
            Require((bool)exportLargest.Invoke(ui,new object[]{largestExport}),"Could not export the displayed selection.");
            Require(!(bool)typeof(Studio).GetMethod("ExportTo",Private).Invoke(ui,new object[]{replayExport}),
                "Main editor export remained active in the largest-body preview.");
            var largest = Field<FamilyComparisonSample>(ui,"editorLargest");
            double largestVolume = Plate.ReadStl(largestExport).VolumeMm3;
            Require(largest.BodyCount==1 && Math.Abs(largestVolume-largest.MaterialMm3)<.001,"Largest export changed geometry.");
            Console.WriteLine("Editor selection: " + Control<TextBlock>(ui,"EditorLargestMeasures").Text);
            Click(ui,"EditorLargestBack");
            Require(count.Text=="4" && ExportDigest(ui,replayExport)==fullHash,"Inspecting the largest body changed the original.");
            Require(!(bool)exportLargest.Invoke(ui,new object[]{largestExport}),"Closed selection was still exportable.");
            Click(ui,"EditorFitOne");
            Require(mode.IsChecked == true && count.Text=="—","Single-body shortcut retained a stale count.");
            Require(!ready.IsEnabled,"An ordinary-porosity export was left active after changing modes.");
            Click(ui,"CancelBuildButton");
            await Until(() => Field<object>(ui,"job") == null,"Single-body cancellation timed out.");
            Require(!ready.IsEnabled && count.Text=="—" && !Control<Button>(ui,"EditorLargestOpen").IsVisible,
                "A cancelled calibration published a mesh or its old count.");
            Click(ui,"BuildButton");
            await FinishSingleBodyBuild(ui);
            Require(count.Text=="1" && !Control<Button>(ui,"EditorLargestOpen").IsVisible,"Completed fit did not show one body.");
            var summary = Control<TextBlock>(ui,"SingleBodySummary");
            Require(summary.IsVisible && summary.Text.Contains("Цель достигнута"),"Missing calibrated status: " + summary.Text);
            var hash = ExportDigest(ui,export);
            double wall = Field<double?>(ui,"fittedThickness").Value;
            double volume = Plate.ReadStl(export).VolumeMm3;
            double porosity = 100*(1-volume/host.VolumeMm3);
            Require(Math.Abs(porosity-70)<.0001 && wall > 1.25 && wall < 1.29,
                "One-body calibration missed the independently measured sleeve target.");
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "Control sleeve: period 8 mm N24, wall {0:R} mm, material {1:R} mm3, exported void {2:R}%, SHA256 {3}.",
                wall,volume,porosity,hash));
            Console.WriteLine(summary.Text);
            Click(ui,"SaveButton");
            var saved = ProjectFile.Read(projectPath);
            Require(saved.version == 13 && saved.singleBodyPorosity && saved.targetPorosityPercent == 70 &&
                saved.boundaryMesh != null && saved.nominalWallMm == wall,"Save lost calibrated project data.");
            if (artifacts != null)
            {
                File.Copy(projectPath,Path.Combine(artifacts,"i2-y-single-body-sleeve.tpms.json"),true);
                await Task.Run(() => Geometry.WriteStl(Geometry.Build(saved.ToSpec(),host,CancellationToken.None),
                    Path.Combine(artifacts,"I2Y-before-selection.stl")));
            }
            mode.IsChecked = false;
            var load = typeof(Studio).GetMethod("LoadFileAsync",Private);
            Require(await (Task<bool>)load.Invoke(ui,new object[]{projectPath,null}) && mode.IsChecked == true,
                "Reopening the saved project lost the selected mode.");
            Click(ui,"BuildButton");
            await FinishSingleBodyBuild(ui);
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"single-body-sleeve");
            Require(ExportDigest(ui,replayExport)==hash, "Reopened project changed its calibrated STL.");
            Click(ui,"EditorPairOpen");
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);
            var pairMode = Control<CheckBox>(ui,"PairSingleBody");
            Require(pairMode.IsChecked == true,"Comparison did not inherit the editor mode.");
            Control<ComboBox>(ui,"PairSecond").SelectedValue = SurfaceKind.SchwarzP;
            Click(ui,"PairBuild");
            await Until(() => Field<object>(ui,"pairBuildWork") == null,"Paired single-body fit timed out.",14);
            var pair = Field<FamilyComparisonResult>(ui,"pairResult");
            Require(pair != null && pair.First.BodyCount==1 && pair.Second.BodyCount==1 &&
                pair.First.SingleBody != null && pair.Second.SingleBody != null &&
                pair.First.ThicknessMm==wall && Math.Abs(pair.First.PorosityPercent-porosity)<1e-6 &&
                Control<TextBlock>(ui,"PairFitA").IsVisible && Control<TextBlock>(ui,"PairFitB").IsVisible,
                "Paired mode produced different geometry or hid the result.");
            pairMode.IsChecked = false;
            Require(Field<FamilyComparisonResult>(ui,"pairResult")==null,"Comparison retained the stale mesh after toggling.");
            Click(ui,"PairBack");
            Require(mode.IsChecked == true && ExportDigest(ui,replayExport) == hash,
                "Changing comparison options changed the editor.");
            // A small coupon exercises the exportable best-effort state cheaply.
            var coupon = new Spec {Kind=SurfaceKind.Gyroid,Period=8,Thickness=1,Samples=12,XMax=8,YMax=8,ZMax=8};
            ProjectFile.FromSingleBody(coupon,false,null,null,Catalog.All,1).Save(projectPath);
            Require(await (Task<bool>)load.Invoke(ui,new object[]{projectPath,null}),"Could not load the fallback coupon.");
            Click(ui,"BuildButton");
            await FinishSingleBodyBuild(ui);
            Require(summary.IsVisible && summary.Text.Contains("вне допуска"),"Unattainable 1% was not identified: "+summary.Text);
            ExportDigest(ui,replayExport);
            Console.WriteLine("Exportable fallback: " + summary.Text);
        }
        finally
        {
            window.Hide();
            File.Delete(projectPath);
            File.Delete(replayExport);
            if (artifacts == null) { File.Delete(export); File.Delete(fullExport); File.Delete(largestExport); }
        }
    }
}
