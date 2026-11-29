using System;
using System.IO;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        internal static SaveFileDialog StlSaveDialog(string title, string modelName)
        {
            // Family labels may contain mathematical notation such as the two stars in I₂–Y**.
            string[] parts = modelName.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries);
            string name = String.Join("-", parts).Trim(' ', '.', '-');
            return new SaveFileDialog {
                Title = title, Filter = "Бинарный STL (*.stl)|*.stl", DefaultExt = ".stl",
                FileName = (name.Length == 0 ? "Модель" : name) + ".stl"
            };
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
            var dialog = StlSaveDialog("Экспорт варианта " + label, label);
            if (dialog.ShowDialog(Window) != true || result != pairResult) return;
            try
            {
                if (ExportComparedFamily(first, dialog.FileName))
                    Find<TextBlock>("PairStatus").Text = "Сохранён STL варианта " + label + " · " + Path.GetFileName(dialog.FileName);
            }
            catch (Exception error) { Report(error); }
        }

        internal bool ExportComparedFamily(bool first, string path)
        {
            var result = pairResult;
            if (result == null || pairBodyEditWork != null) return false;
            Geometry.WriteStl((first ? result.First : result.Second).Mesh, path);
            return true;
        }
    }
}
