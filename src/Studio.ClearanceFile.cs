using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        async Task SelectPathFile()
        {
            var dialog = new OpenFileDialog {
                Title = "Проверить путь внутри материала",
                Filter = "Координаты пути (*.csv)|*.csv"
            };
            string examples = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "examples");
            if (Directory.Exists(examples)) dialog.InitialDirectory = examples;
            if (dialog.ShowDialog(Window) == true) await CheckPathFile(dialog.FileName);
        }

        async Task CheckPathFile(string filename)
        {
            if (!inspectingPath || pathWork != null || pathResult == null || stale || mesh == null) return;
            var model = mesh;
            var axis = pathAxis;
            double from = pathFromMm, to = pathToMm;
            await RunPathAnalysis("Проверяем отрезки пути из CSV по поверхности модели…",async token => {
                var verified=await Task.Run(() => {
                    var path=ReadPathPoints(filename,token);
                    return MorphClearance.VerifyPath(model,axis,from,to,path,token);
                },token);
                token.ThrowIfCancellationRequested();
                AcceptPathProof(verified,true);
            });
        }

        static V3[] ReadPathPoints(string filename, CancellationToken token)
        {
            using (var stream = File.OpenRead(filename))
            using (var reader = new StreamReader(stream))
            {
                if (stream.Length > 8 * 1024 * 1024)
                    throw new InvalidDataException("Файл пути превышает 8 МиБ.");
                string header = reader.ReadLine();
                if (!String.Equals(header == null ? "" : header.Trim(), "x_mm,y_mm,z_mm", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("В первой строке CSV ожидаются столбцы x_mm,y_mm,z_mm.");
                var path = new List<V3>();
                string line;
                int lineNumber = 1;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNumber++;
                    token.ThrowIfCancellationRequested();
                    if (String.IsNullOrWhiteSpace(line)) continue;
                    var fields = line.Split(',');
                    double x, y, z;
                    if (fields.Length != 3 || !TryPathCoordinate(fields[0], out x) ||
                        !TryPathCoordinate(fields[1], out y) || !TryPathCoordinate(fields[2], out z))
                        throw new InvalidDataException("Строка "+lineNumber+" должна содержать три координаты в миллиметрах. Десятичный разделитель в CSV — точка.");
                    path.Add(new V3(x, y, z));
                }
                return path.ToArray();
            }
        }

        static bool TryPathCoordinate(string field, out double coordinate)
        {
            return double.TryParse(field, NumberStyles.Float, CultureInfo.InvariantCulture, out coordinate) &&
                   !double.IsNaN(coordinate) && !double.IsInfinity(coordinate);
        }
    }
}
