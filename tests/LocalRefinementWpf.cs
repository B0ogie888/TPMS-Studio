using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task AwaitRefinedModel(Studio ui)
    {
        var status = Control<TextBlock>(ui,"Status");
        var export = Control<Button>(ui,"ExportButton");
        await Until(() => Field<object>(ui,"job")==null && (export.IsEnabled || status.Text.StartsWith("Построение не выполнено")),
                    "Refined model did not finish building.",15);
        Require(export.IsEnabled && status.Text.StartsWith("Модель готова"),"Build failed: "+status.Text);
    }

    static async Task CheckLocalRefinement(string[] args)
    {
        string scratch = args[2], artifacts = args.Length > 3 ? args[3] : null;
        string stl = Path.Combine(artifacts ?? scratch,"local-sleeve.stl");
        string saved = Path.Combine(artifacts ?? scratch,"local-sleeve.tpms.json");
        string repeat = Path.Combine(scratch,"reopened.stl");
        var ui = new Studio(args[0]);
        var window = ui.Window;
        window.ShowActivated=false;
        window.ShowInTaskbar=false;
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=SystemParameters.VirtualScreenLeft-window.Width-100;
        window.Top=SystemParameters.VirtualScreenTop;
        window.Show();
        try
        {
            await AwaitRefinedModel(ui);
            var refine=Control<CheckBox>(ui,"LocalRefinement");
            var bridge=Control<CheckBox>(ui,"MorphBridgeBand");
            var high=Control<RadioButton>(ui,"High");
            var report=Control<TextBlock>(ui,"RefinementReport");
            var export=Control<Button>(ui,"ExportButton");
            Require(high.IsChecked==true && refine.IsChecked==false && !report.IsVisible,
                    "Unexpected refinement in the uniform sleeve project.");
            bridge.IsChecked=true;
            refine.IsChecked=true;
            Require(!export.IsEnabled && !report.IsVisible && high.IsChecked==true,"Editing quality kept stale geometry.");
            Click(ui,"BuildButton");
            await AwaitRefinedModel(ui);
            var mesh = Field<MeshData>(ui,"mesh");
            var stats=mesh.Refinement;
            Require(stats!=null && stats.RefinedCells>0 && stats.BaseCells>=stats.RefinedCells &&
                    stats.FineCells>0 && stats.MinStepMm>0 && stats.MinStepMm<stats.BaseStepMm,"Missing measured refinement.");
            string measurements=report.Text;
            Require(report.IsVisible && measurements.Contains(stats.RefinedCells.ToString("N0",CultureInfo.GetCultureInfo("ru-RU"))),
                    "The displayed refinement count differs from the built mesh.");

            var scroll=Control<ScrollViewer>(ui,"ParameterScroll");
            scroll.ScrollToEnd();
            window.UpdateLayout();
            var compare=Control<Button>(ui,"CompareHigh");
            Require(compare.IsVisible && compare.IsEnabled,"Uniform-high comparison unavailable.");
            string original=ExportDigest(ui,stl);
            Click(ui,"CompareHigh");
            Require(export.IsEnabled && Field<object>(ui,"comparisonWork")!=null,"Comparison replaced the current build.");
            await Until(()=>Field<object>(ui,"comparisonWork")==null,"High-detail comparison timed out.",15);
            var difference=Control<TextBlock>(ui,"RefinementDifference");
            Require(difference.IsVisible && difference.Text.Contains("Локальная") && difference.Text.Contains("Высокая") &&
                    difference.Text.Contains("Разница объёмов") && difference.Text.Contains("Тел в полосе"),
                    "Incomplete geometry comparison: "+difference.Text);
            Require(ReferenceEquals(mesh,Field<MeshData>(ui,"mesh")) && export.IsEnabled &&
                    ExportDigest(ui,repeat)==original,"Comparison changed the active local STL.");
            Console.WriteLine(measurements.Replace("\n"," ")); Console.WriteLine(difference.Text);

            typeof(Studio).GetField("projectPath",Private).SetValue(ui,saved);
            Click(ui,"SaveButton");
            Require(File.Exists(saved),"WPF Save did not write the refined project.");
            var data=ProjectFile.Read(saved);
            Require(data.version==12 && data.ToSpec().LocalRefinement && data.ToSpec().Samples==24 &&
                    data.RestoreMorph().BridgeBand && data.RestorePlate().FaceCount==224740,
                    "Saved project lost local quality, transition bridges or embedded source.");
            refine.IsChecked=false;
            Require(!export.IsEnabled && !compare.IsVisible && !difference.IsVisible && !report.IsVisible,
                    "Uniform mode displays stale local statistics.");
            var load=typeof(Studio).GetMethod("LoadFileAsync",Private);
            Require(await (Task<bool>)load.Invoke(ui,new object[]{saved,null}),"Could not reopen the refined project.");
            Require(refine.IsChecked==true && high.IsChecked==true && bridge.IsChecked==true,"WPF restore lost options.");
            Click(ui,"BuildButton");
            await AwaitRefinedModel(ui);
            Require(report.Text==measurements,"Reopened v12 changed the grid statistics.");
            Click(ui,"CompareHigh");
            await Until(()=>Field<object>(ui,"comparisonWork")==null,"Repeated comparison timed out.",15);
            Control<Expander>(ui,"ProfileExpander").IsExpanded=false;
            scroll.ScrollToEnd();
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"local-refinement");
            Require(ExportDigest(ui,repeat)==original,"Reopened v12 did not reproduce the STL.");
            Console.WriteLine("WPF local v12 round-trip and comparison passed. STL SHA256 "+original);
        }
        finally { window.Hide(); }
    }
}
