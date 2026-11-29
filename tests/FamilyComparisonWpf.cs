using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static void PairKey(Studio ui, Key key)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice,PresentationSource.FromVisual(ui.Window),0,key)
            {RoutedEvent = Keyboard.PreviewKeyDownEvent};
        ui.Window.RaiseEvent(args);
        Require(args.Handled,"Unhandled comparison shortcut " + key);
    }

    static bool ExportPairResult(Studio ui, bool first, string path)
    {
        return (bool)typeof(Studio).GetMethod("ExportComparedFamily",Private).Invoke(ui,new object[]{first,path});
    }

    static void SavePairPath(string directory, string name, PoreRouteResult route)
    {
        using (var writer = new StreamWriter(Path.Combine(directory,name + ".csv")))
        {
            writer.WriteLine("x_mm,y_mm,z_mm");
            foreach (var point in route.Path)
                writer.WriteLine(string.Format(CultureInfo.InvariantCulture,"{0:R},{1:R},{2:R}",point.X,point.Y,point.Z));
        }
    }

    static async Task CheckFamilyComparison(string[] args)
    {
        string artifacts = args.Length > 3 ? args[3] : null;
        string host = Path.Combine(Path.GetDirectoryName(args[0]),"tapered-sleeve.stl");
        string exportA = Path.Combine(artifacts ?? args[2],"I2Y.stl");
        string exportB = Path.Combine(artifacts ?? args[2],"SchwarzP.stl");
        string staleFile = Path.Combine(args[2],"stale.stl");
        var ui = new Studio(host);
        var window = ui.Window;
        window.ShowInTaskbar = false; window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - window.Width - 100;
        window.Top = SystemParameters.VirtualScreenTop;
        window.Width=920; window.Height=680;
        window.Show();
        try
        {
            var mainExport = Control<Button>(ui,"ExportButton");
            await Until(() => mainExport.IsEnabled,"Startup STL import did not finish.");
            Control<RadioButton>(ui,"High").IsChecked = true;
            Click(ui,"BuildButton");
            await Until(() => mainExport.IsEnabled && Field<object>(ui,"job")==null,"Export on the original sleeve is unavailable.");
            MeshData original = Field<MeshData>(ui,"mesh");
            bool dirty = Field<bool>(ui,"projectChanged");
            Click(ui,"OpenAdvisor");
            Control<ListBox>(ui,"AdvisorGroups").SelectedItem=Catalog.Mechanics;
            var rows = StructureAdvisor.ForGroup(Catalog.Mechanics);
            Control<ListBox>(ui,"AdvisorCases").SelectedIndex=Array.FindIndex(rows,c => c.Families.Contains(SurfaceKind.I2Y));
            Click(ui,"AdvisorPairOpen");
            window.UpdateLayout();
            var first = Control<ComboBox>(ui,"PairFirst"); var second = Control<ComboBox>(ui,"PairSecond");
            Require(Equals(first.SelectedValue,SurfaceKind.I2Y) && Equals(second.SelectedValue,SurfaceKind.SchwarzP),
                    "The active guide case did not populate both defaults.");
            first.SelectedValue = SurfaceKind.SchwarzP;
            Require(Equals(second.SelectedValue,SurfaceKind.I2Y),"Duplicate swap did not preserve distinct families.");
            first.SelectedValue = SurfaceKind.I2Y;
            var target = Control<TextBox>(ui,"PairTarget");
            target.Text = "абв";
            Console.WriteLine("Checking invalid pair input.");
            Click(ui,"PairBuild");
            Require(Control<TextBlock>(ui,"PairStatus").Text.Contains("Введите число"),"Missing invalid-target feedback.");
            target.Text = "70,0";
            Console.WriteLine("Checking cancellation.");
            Click(ui,"PairBuild"); Click(ui,"PairCancel");
            await Until(() => Field<object>(ui,"pairBuildWork")==null,"Comparison cancellation failed.");
            Require(Field<FamilyComparisonResult>(ui,"pairResult")==null,"Cancelled comparison published geometry.");
            Console.WriteLine("Building reference pair.");
            Click(ui,"PairBuild");
            await Until(() => Field<object>(ui,"pairBuildWork")==null,"Sleeve comparison timed out.");
            var pair = Field<FamilyComparisonResult>(ui,"pairResult");
            Require(pair != null,"Sleeve comparison failed: " + Control<TextBlock>(ui,"PairStatus").Text);
            Require(pair.First.BodyCount==4 && Math.Abs(pair.First.PorosityPercent-69.9151)<0.002 &&
                    Math.Abs(pair.Second.PorosityPercent-70)<0.101, "Unexpected numeric results on the sleeve.");
            Require(Control<ItemsControl>(ui,"PairMetricsA").Items.Count==4 && Control<ItemsControl>(ui,"PairMetricsB").Items.Count==4,
                    "Metrics missing from one of the sample panels.");
            var previews=Field<Preview[]>(ui,"pairPreviews");
            previews[0].SetView("top");
            Require(Field<double>(previews[0],"pitch")==Field<double>(previews[1],"pitch"),"Cameras did not follow one another.");
            previews[1].ResetView();
            window.UpdateLayout();
            var button=Control<Button>(ui,"PairBuild");
            var bounds=button.TranslatePoint(new Point(button.ActualWidth,button.ActualHeight),window);
            Require(bounds.X<=window.ActualWidth && bounds.Y<=window.ActualHeight,"Comparison actions clipped at minimum width.");
            Require(Control<Button>(ui,"PairExportA").IsVisible && Control<Button>(ui,"PairExportB").IsVisible
                && ExportPairResult(ui,true,exportA) && ExportPairResult(ui,false,exportB),"Failed to export both variants.");
            await CheckPairPoresUi(ui);
            if (artifacts != null)
            {
                var proof = Field<FamilyPoreComparison>(ui,"pairPoreProof");
                SavePairPath(artifacts,"I2Y-route",proof.First);
                SavePairPath(artifacts,"SchwarzP-route",proof.Second);
            }
            window.Width = 1240; window.Height = 835;
            Control<ScrollViewer>(ui,"PairScroll").ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"family-comparison");
            await CheckComparedBodies(ui, pair, artifacts, args[2], exportA);
            target.Text = "65";
            Require(!Control<StackPanel>(ui,"PairResults").IsVisible && Field<FamilyComparisonResult>(ui,"pairResult")==null
                    && !ExportPairResult(ui,true,staleFile) && !File.Exists(staleFile),"A stale variant was exportable.");
            PairKey(ui,Key.Escape);
            Require(Control<Grid>(ui,"AdvisorPage").IsVisible,"Escape did not restore the guide.");
            PairKey(ui,Key.Escape);
            Require(mainExport.IsVisible && mainExport.IsEnabled && ReferenceEquals(original,Field<MeshData>(ui,"mesh"))
                    && dirty==Field<bool>(ui,"projectChanged") && Control<RadioButton>(ui,"WallMode").IsChecked==true,
                    "Comparison changed the original solid, mode or dirty state.");
            Control<RadioButton>(ui,"GradeMode").IsChecked=true;
            Click(ui,"EditorPairOpen");
            window.UpdateLayout();
            Require(Control<TextBlock>(ui,"PairModeNote").Text.Contains("Зоны"),"Missing uniform-fill notice in a zoned project.");
            Click(ui,"PairBuild");
            await Until(() => Field<object>(ui,"pairBuildWork")==null,"Comparison from a zoned project timed out.");
            Require(Field<FamilyComparisonResult>(ui,"pairResult")!=null,"Zoned source project prevented comparison.");
            Click(ui,"PairBack");
            Require(Control<RadioButton>(ui,"GradeMode").IsChecked==true,"Returning lost the original zone mode.");
            await CheckNewComparedFamilies(ui,artifacts);
            Console.WriteLine("STL sleeve at 8 mm, N24, target 70%: I2Y {0:F6} mm3/{1:F4}%/{2} bodies; Schwarz P {3:F6} mm3/{4:F4}%/{5} bodies.",
                pair.First.MaterialMm3,pair.First.PorosityPercent,pair.First.BodyCount,
                pair.Second.MaterialMm3,pair.Second.PorosityPercent,pair.Second.BodyCount);
            Console.WriteLine("Advisor and editor entry, both exports, distinct family swap, invalid input, cancellation, synchronized views, stale reset and restoration passed.");
        }
        finally
        {
            window.Hide();
            if (artifacts==null) { File.Delete(exportA); File.Delete(exportB); }
            File.Delete(staleFile);
        }
    }
}
