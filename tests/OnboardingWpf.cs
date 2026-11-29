using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task AwaitExport(Studio ui)
    {
        await Until(() => Control<Button>(ui,"ExportButton").IsEnabled && Field<object>(ui,"job") == null,
                    "No completed model available for export.");
    }

    static async Task CheckOnboarding(string[] args)
    {
        await CheckBrokenStartup(args[2]);
        string artifacts = args.Length > 3 ? args[3] : null;
        var createDialog = typeof(Studio).GetMethod("StlSaveDialog",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        foreach (var kind in Catalog.ForGroup(Catalog.All))
        {
            string family = Catalog.Name(kind);
            foreach (string caption in new[] {family, "A - " + family, family + " → " + Catalog.Name(SurfaceKind.I2Y)})
            {
                var dialog = (Microsoft.Win32.SaveFileDialog)createDialog.Invoke(null, new object[] {"Экспорт", caption});
                Require(dialog.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                        Path.GetExtension(dialog.FileName) == ".stl" && Path.GetFileNameWithoutExtension(dialog.FileName).Length > 0,
                        "Invalid Windows STL name for " + caption);
            }
        }
        var ui = new Studio(null);
        var window = ui.Window;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Width = 920;
        window.Height = 680;
        window.Show();
        try
        {
            await AwaitExport(ui);
            var build = Control<Button>(ui,"BuildButton");
            var export = Control<Button>(ui,"ExportButton");
            var period = Control<TextBox>(ui,"Period");
            Require(period.TranslatePoint(new Point(0,period.ActualHeight),build).Y < 0,
                    "Period is below the visible parameter area on first launch.");

            var category = Control<ComboBox>(ui,"Category");
            var families = Control<ComboBox>(ui,"SurfaceChoices");
            foreach (string group in Catalog.Groups)
            {
                category.SelectedItem = group;
                var actual = families.Items.Cast<KeyValuePair<SurfaceKind,string>>().Select(pair => pair.Key);
                Require(actual.SequenceEqual(Catalog.ForGroup(group)), "Incorrect family filter: " + group);
            }
            category.SelectedItem = Catalog.Mechanics;
            families.SelectedValue = SurfaceKind.Lidinoid;
            Require(!export.IsEnabled && (string)build.Content == "Обновить модель", "Stale geometry was exportable.");
            Click(ui,"BuildButton");
            Click(ui,"CancelBuildButton");
            await Until(() => !Control<Button>(ui,"CancelBuildButton").IsVisible && Field<object>(ui,"job") == null,
                        "Cancel did not restore the editor.");
            Require(!export.IsEnabled && Control<TextBlock>(ui,"Status").Text.Contains("отменено"),
                    "The cancelled result was published.");
            Click(ui,"BuildButton");
            await AwaitExport(ui);
            Require(Control<TextBlock>(ui,"SurfaceTitle").Text == Catalog.Name(SurfaceKind.Lidinoid),
                    "The selected family did not reach the viewport: " + Control<TextBlock>(ui,"SurfaceTitle").Text);

            window.Width = 1240;
            window.Height = 830;
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"interface-beta18");
            Click(ui,"PoreOpen");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Require(!build.IsVisible && Control<Button>(ui,"PoreClose").IsVisible, "Unexpected actions in pore inspection.");
            Click(ui,"PoreClose");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Require(build.IsVisible, "The editor did not restore the build action.");

            await CheckFamilyExample(ui, args, "split-p", SurfaceKind.SplitP, Catalog.Acoustics);
            await CheckFamilyExample(ui, args, "lidinoid", SurfaceKind.Lidinoid, Catalog.Mechanics);
            await CheckFamilyExample(ui, args, "i2-y", SurfaceKind.I2Y, Catalog.Mechanics);
            await CheckFamilyExample(ui, args, "schwarz-clp", SurfaceKind.SchwarzCLP, Catalog.Mechanics);
            await CheckFamilyExample(ui, args, "pmy", SurfaceKind.PMY, Catalog.Mechanics);
            var load = typeof(Studio).GetMethod("LoadFileAsync",Private);
            string sleeve = Path.Combine(Path.GetDirectoryName(args[0]),"iwp-fischer-koch-s-sleeve-local.tpms.json");
            Require(await (Task<bool>)load.Invoke(ui,new object[]{sleeve,null}), "The local sleeve project did not load.");
            window.Width = 920;
            window.Height = 680;
            Click(ui,"BuildButton");
            await AwaitExport(ui);
            window.UpdateLayout();
            var view = Control<ContentControl>(ui,"ViewportHost");
            var compare = Control<Button>(ui,"CompareHigh");
            Require(view.ActualHeight > 170 && !Control<Expander>(ui,"ProfileExpander").IsExpanded,
                    "The expanded report obscured the model on a short screen.");
            Require(compare.IsVisible && compare.TranslatePoint(new Point(), view).X >= -1,
                    "Mesh comparison is outside the model results.");
            Require(Control<Button>(ui,"RemovedOpen").IsVisible && Control<Button>(ui,"PathOpen").IsVisible,
                    "Transition checks are missing after opening the saved sleeve.");
            Snapshot(ui,artifacts,"interface-transition-compact");
            Console.WriteLine("First launch, compact layout, all catalog filters, cancel/rebuild, five family project and STL round trips, pore inspector, saved transition and visible mesh comparison passed.");
        }
        finally { window.Hide(); }
    }

    static async Task CheckBrokenStartup(string directory)
    {
        string broken = Path.Combine(directory, "broken.tpms.json");
        string valid = Path.Combine(directory, "recovery.tpms.json");
        string stl = Path.Combine(directory, "recovery.stl");
        File.WriteAllText(broken, "{");
        var ui = new Studio(broken);
        var window = ui.Window;
        window.ShowActivated = window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        try
        {
            window.Show();
            await Until(() => Control<TextBlock>(ui,"Status").Text.Contains(Path.GetFileName(broken)),
                "The startup error did not identify the broken project.");
            var export = typeof(Studio).GetMethod("ExportTo",Private);
            Require(Field<object>(ui,"job") == null && Field<object>(ui,"mesh") == null &&
                Field<string>(ui,"projectPath") == null && !Control<Button>(ui,"ExportButton").IsEnabled &&
                !(bool)export.Invoke(ui,new object[]{stl}) && !File.Exists(stl), "A broken project produced a demo STL.");
            Require(Control<Border>(ui,"StateBanner").IsVisible && Control<Button>(ui,"OpenButton").IsEnabled,
                "The failed startup did not leave the editor ready to open another project.");

            var box = new Spec {Kind=SurfaceKind.SchwarzP, XMax=8, YMax=8, ZMax=8, Period=8, Thickness=1, Samples=16};
            ProjectFile.FromSpec(box,false).Save(valid);
            var open = typeof(Studio).GetMethod("LoadFileAsync",Private);
            Require(await (Task<bool>)open.Invoke(ui,new object[]{valid,null}), "Could not recover by opening a valid project.");
            Click(ui,"BuildButton");
            await AwaitExport(ui);
            Require(Control<TextBlock>(ui,"SurfaceTitle").Text == Catalog.Name(SurfaceKind.SchwarzP) &&
                (bool)export.Invoke(ui,new object[]{stl}) && File.Exists(stl), "The recovered project did not export its own model.");
            Console.WriteLine("Broken startup: visible error, no build, disabled export; a valid Schwarz P project then opened and exported.");
        }
        finally { window.Close(); File.Delete(stl); File.Delete(valid); File.Delete(broken); }
    }

    static async Task CheckFamilyExample(Studio ui, string[] args, string example, SurfaceKind kind, string group)
    {
        string file = example + ".tpms.json";
        string project = Path.Combine(args[2], file);
        string stl = Path.Combine(args[2], example + ".stl");
        var load = typeof(Studio).GetMethod("LoadFileAsync", Private);
        var category = Control<ComboBox>(ui,"Category");
        var families = Control<ComboBox>(ui,"SurfaceChoices");
        try
        {
            File.Copy(Path.Combine(Path.GetDirectoryName(args[0]), file), project);
            Require(await (Task<bool>)load.Invoke(ui,new object[]{project,null}), "Could not open " + file);
            category.SelectedItem = group;
            Require(Equals(families.SelectedValue,kind), "Changing category lost " + kind);
            Click(ui,"BuildButton");
            await AwaitExport(ui);
            Require(Control<TextBlock>(ui,"SurfaceTitle").Text == Catalog.Name(kind), "Wrong preview for " + file);
            string first = ExportDigest(ui,stl);
            var body = await Task.Run(() => Plate.ReadStl(stl));
            double porosity = 100 * (1 - body.VolumeMm3 / (16 * 16 * 8));
            Require(Math.Abs(porosity - 70) <= 0.1, "Unexpected exported porosity for " + kind);
            Click(ui,"SaveButton");
            Require(await (Task<bool>)load.Invoke(ui,new object[]{project,null}), "Could not reopen " + file);
            Require(Equals(families.SelectedValue,kind) && Equals(category.SelectedItem,group)
                    && Control<RadioButton>(ui,"PorosityMode").IsChecked == true, "Project settings did not round trip for " + kind);
            Click(ui,"BuildButton");
            await AwaitExport(ui);
            Require(ExportDigest(ui,stl) == first, "Reopened project changed the " + kind + " export.");
            Console.WriteLine("{0} project and STL reopened; exported porosity {1:F4} %.", kind, porosity);
        }
        finally { File.Delete(project); File.Delete(stl); }
    }
}
