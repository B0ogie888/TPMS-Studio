using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        const int CuraStlFilter = 2;
        int stlFilterIndex = 1;

        internal static SaveFileDialog StlSaveDialog(string title, string modelName)
        {
            // Family labels may contain mathematical notation such as the two stars in I₂–Y**.
            string[] parts = modelName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries);
            string name = String.Join("-", parts).Trim(' ', '.', '-');
            return new SaveFileDialog {
                Title = title, Filter = "STL расчётной сетки (*.stl)|*.stl|STL для Cura (*.stl)|*.stl", DefaultExt = ".stl",
                FileName = (name.Length == 0 ? "Модель" : name) + ".stl"
            };
        }

        string ChooseStlPath(string title, string modelName)
        {
            var dialog = StlSaveDialog(title, modelName);
            dialog.FilterIndex = stlFilterIndex;
            if (dialog.ShowDialog(Window) != true) return null;
            stlFilterIndex = dialog.FilterIndex;
            return dialog.FileName;
        }

        bool WriteSelectedStl(MeshData model, string path, Spec region, Plate host, Action<string> status)
        {
            if (stlFilterIndex != CuraStlFilter)
            {
                Geometry.WriteStl(model, path);
                status("STL сохранён  ·  " + path);
                return true;
            }
            double domainMm3 = Porosity.RegionVolumeMm3(region, host);
            var panel = new StackPanel { Margin = new Thickness(18) };
            var message = new TextBlock { Text = "Подготовка рёбер и проверка замкнутости сетки…" };
            var cancel = new Button { Content = "Отмена", HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 3, 12, 3) };
            panel.Children.Add(message);
            panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 5, Margin = new Thickness(0, 10, 0, 0) });
            panel.Children.Add(cancel);
            var progress = new Window { Owner = Window, Title = "Экспорт STL для Cura", Content = panel,
                Width = 370, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
            string result = null;
            Exception failure = null;
            bool finished = false;
            using (var request = new CancellationTokenSource())
            {
                Action stop = delegate { cancel.IsEnabled = false; message.Text = "Отмена экспорта…"; request.Cancel(); };
                cancel.Click += delegate { stop(); };
                progress.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                    if (!finished) { e.Cancel = true; stop(); }
                };
                progress.Loaded += async delegate {
                    try
                    {
                        result = await Task.Run(delegate {
                            var prepared = StlForSlicer.Prepare(model, region, host, request.Token);
                            double material = Porosity.MeshVolumeMm3(prepared, request.Token);
                            Geometry.WriteStl(prepared, path, request.Token);
                            return String.Format(Ru, "STL для Cura сохранён · {0:N0} треугольников · {1:N3} мм³ · пористость {2:0.###} % · {3}",
                                prepared.Indices.Length / 3, material, 100 * (1 - material / domainMm3), Path.GetFileName(path));
                        });
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception error) { failure = error; }
                    finally { finished = true; progress.Close(); }
                };
                progress.ShowDialog();
            }
            if (failure != null) throw new InvalidOperationException("Не удалось сохранить STL для Cura. " + failure.Message, failure);
            status(result ?? "Экспорт STL для Cura отменён.");
            return result != null;
        }

        void SetupPairExports(string firstButton, string secondButton)
        {
            Find<Button>(firstButton).Click += delegate { ChooseComparedStl(true); };
            Find<Button>(secondButton).Click += delegate { ChooseComparedStl(false); };
        }

        void ChooseComparedStl(bool first)
        {
            var result = pairResult;
            if (result == null || pairBodyEditWork != null) return;
            var sample = first ? result.First : result.Second;
            string label = (first ? "A" : "B") + " - " + Catalog.Name(sample.Kind);
            string path = ChooseStlPath("Экспорт варианта " + label, label);
            if (path == null || result != pairResult) return;
            try { ExportComparedFamily(first, path); }
            catch (Exception error) { Report(error); }
        }

        internal bool ExportComparedFamily(bool first, string path)
        {
            var result = pairResult;
            if (result == null || pairBodyEditWork != null) return false;
            return WriteSelectedStl((first ? result.First : result.Second).Mesh, path, result.DomainSpec, result.DomainHost, PairStatus);
        }
    }
}
