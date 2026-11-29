using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static void CheckGyroid28Host(Plate body)
    {
        Require(body != null && body.IsSolid && body.FaceCount == 605472, "The full Gyroid STL was not loaded.");
        Require(body.XMin == 0 && body.YMin == 0 && body.ZMin == 0 &&
                body.XMax == 28 && body.YMax == 28 && body.ZMax == 28, "Imported Gyroid bounds changed.");
        Require(Math.Abs(body.VolumeMm3-7729.165167761267) < 1e-6, "Imported Gyroid material volume changed.");
    }

    static async Task CheckGyroidRoundTrip(string[] args)
    {
        string example = args[0], artifacts = args.Length > 3 ? args[3] : null, output = artifacts ?? args[2];
        string hostPath = Path.Combine(output,"Gyroid28.stl");
        string nestedPath = Path.Combine(output,"Gyroid28-inner-Gyroid.stl");
        var ui = new Studio(example);
        var window = ui.Window;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft-2000;
        window.Width = 1270;
        window.Height = 850;
        window.Show();
        try
        {
            await Until(() => Control<Button>(ui,"ExportButton").IsEnabled && Field<object>(ui,"job") == null,
                "The 28 mm Gyroid example did not build.");
            string digest = ExportDigest(ui,hostPath);
            Require(digest == "a8c3f8196602929aa886aaf9f3cf5b992633a89567747dc59557d75c9ac916c5",
                "The initial Gyroid STL differs from the original 605472-triangle reproducer.");

            // File selection, drag and drop and command-line STL opening all call this WPF import path.
            var import = typeof(Studio).GetMethod("ImportAndBuild",Private);
            Require(await (Task<bool>)import.Invoke(ui,new object[] {hostPath}), "The application's STL import failed.");
            Plate body = Field<Plate>(ui,"plate");
            CheckGyroid28Host(body);
            Require(Control<RadioButton>(ui,"StlMode").IsChecked == true, "The imported STL was not the active domain.");
            ExportDigest(ui,nestedPath);
            Plate nested = Plate.ReadStl(nestedPath);
            Require(nested.IsSolid && nested.FaceCount == 605472 &&
                    Math.Abs(nested.VolumeMm3-7458.829749413672) < 1e-6,
                "The nested Gyroid export changed its topology or material volume.");
            string project = Path.Combine(output,"Gyroid28-inner.tpms.json");
            ProjectFile.FromSpec(ProjectFile.Read(example).ToSpec(),false,body,Path.GetFileName(hostPath),null).Save(project);
            CheckGyroid28Host(ProjectFile.Read(project).RestorePlate());
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"Gyroid28-inner");
            Console.WriteLine(String.Format(System.Globalization.CultureInfo.InvariantCulture,
                "WPF Gyroid: bounds [0,28] mm on X/Y/Z; {0} -> {1} faces; {2:F9} -> {3:F9} mm3. Embedded host reopened.",
                body.FaceCount,nested.FaceCount,body.VolumeMm3,nested.VolumeMm3));
        }
        finally { window.Hide(); }
    }
}
