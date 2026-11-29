using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task CheckCuraSleeves(string[] args)
    {
        var seed = ProjectFile.Read(args[0]);
        var spec = seed.ToSpec();
        spec.Kind = SurfaceKind.SchwarzP;
        spec.Thickness = 1.0763549582868648;
        string schwarz = Path.Combine(args[2], "schwarz.tpms.json");
        string raw = Path.Combine(args[2], "reference.stl");
        try
        {
            ProjectFile.FromSingleBody(spec, false, seed.RestorePlate(), seed.plateName, Catalog.All, 70).Save(schwarz);
            await CheckCuraSleeve(args[0], "I2Y", raw, args[3], "66a14dcc599e6a7525ef70afc4d9e813362e7cba876d60cca9d67f87f5812eb6");
            await CheckCuraSleeve(schwarz, "SchwarzP", raw, args[3], "5b1428926e394d4ea69ac8ce2d9218d632ef5da264ab08724ed948b51ea0edb7");
        }
        finally { File.Delete(schwarz); File.Delete(raw); }
    }

    static async Task CheckCuraSleeve(string project, string family, string raw, string directory, string expected)
    {
        var ui = new Studio(project);
        var window = ui.Window;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = SystemParameters.VirtualScreenLeft - 2000;
        window.Show();
        try
        {
            await Until(() => Control<Button>(ui,"ExportButton").IsEnabled, "Sleeve build failed: " + family);
            Require(Control<TextBlock>(ui,"BodyCountStat").Text == "1", "The source fixture has multiple bodies.");
            Require(ExportDigest(ui,raw) == expected, "The source no longer matches the measured sleeve.");
            var dialog = (SaveFileDialog)typeof(Studio).GetMethod("StlSaveDialog", BindingFlags.Static | BindingFlags.NonPublic)
                .Invoke(null, new object[] {"STL", family});
            var filters = dialog.Filter.Split('|');
            int index = Array.FindIndex(filters, item => item.Contains("Cura"));
            Require(index >= 0 && index % 2 == 0, "Missing Cura export type in the Save dialog.");
            var filter = typeof(Studio).GetField("stlFilterIndex", Private);
            filter.SetValue(ui, index / 2 + 1);
            if (family == "I2Y")
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
                timer.Tick += delegate {
                    var progress = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.Owner == window && w.IsVisible);
                    if (progress != null) { timer.Stop(); progress.Close(); }
                };
                timer.Start();
                try {
                    var export = typeof(Studio).GetMethod("ExportTo", Private);
                    Require(!(bool)export.Invoke(ui,new object[]{raw}), "Cancelled export reported success.");
                }
                finally { timer.Stop(); }
                using (var hash = SHA256.Create())
                    Require(Hex(hash.ComputeHash(File.ReadAllBytes(raw))) == expected, "Cancelled export overwrote the destination.");
            }
            string output = Path.Combine(directory, family + ".stl");
            string digest = ExportDigest(ui, output);
            var measured = Plate.ReadStl(output);
            Require(measured.IsSolid && measured.VolumeMm3 > 0, "Cura STL did not reopen.");
            Console.WriteLine("{0}: {1}; {2}", family, Control<TextBlock>(ui, "Status").Text, digest);
            filter.SetValue(ui, dialog.FilterIndex);
            Require(ExportDigest(ui,raw) == expected, "Cura export altered the editable model.");
        }
        finally { window.Hide(); }
    }
}
