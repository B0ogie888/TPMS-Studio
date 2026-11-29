using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        FamilyComparisonSample editorBodies, editorLargest;
        Spec editorBodySpec;
        Plate editorBodyHost;
        CancellationTokenSource editorLargestWork;

        void SetupEditorBodies()
        {
            Find<Button>("EditorLargestOpen").Click += async delegate { await OpenEditorLargest(); };
            Find<Button>("EditorLargestBack").Click += delegate { CloseEditorLargest(); };
            Find<Button>("EditorLargestExport").Click += delegate { ExportEditorLargest(); };
            Find<Button>("EditorFitOne").Click += async delegate {
                if (!CanExport || editorBodies == null || editorBodies.BodyCount < 2 || Spatial) return;
                if (!ByPorosity)
                {
                    double target = editorBodies.PorosityPercent;
                    Find<TextBox>("TargetPercent").Text = Number(target);
                    Find<RadioButton>("PorosityMode").IsChecked = true;
                }
                Find<CheckBox>("SingleBodyMode").IsChecked = true;
                await BuildAsync();
            };
            Window.Closed += delegate { if (editorLargestWork != null) editorLargestWork.Cancel(); };
        }

        void ClearEditorBodies()
        {
            if (Find<Grid>("EditorLargestPage").Visibility == Visibility.Visible) CloseEditorLargest();
            editorBodies = null;
            editorBodySpec = null;
            editorBodyHost = null;
            var count = Find<TextBlock>("BodyCountStat");
            count.Text = "—";
            count.ToolTip = null;
            Find<WrapPanel>("EditorBodyActions").Visibility = Visibility.Collapsed;
        }

        void SetEditorBodies(FamilyComparisonSample sample, Spec spec, Plate host, string error)
        {
            var count = Find<TextBlock>("BodyCountStat");
            if (sample == null)
            {
                count.Text = "н/д";
                count.ToolTip = "Не удалось определить число тел. " + error;
                return;
            }
            count.Text = sample.BodyCount.ToString("N0",Ru);
            if (sample.BodyCount < 2) return;
            editorBodies = sample;
            editorBodySpec = spec;
            editorBodyHost = host;
            Find<WrapPanel>("EditorBodyActions").Visibility = Visibility.Visible;
            Find<Button>("EditorFitOne").Visibility = Visible(!Spatial);
        }

        async Task OpenEditorLargest()
        {
            if (!CanExport || editorBodies == null || editorLargestWork != null) return;
            var source = editorBodies;
            var spec = editorBodySpec;
            var host = editorBodyHost;
            var request = new CancellationTokenSource();
            var token = request.Token;
            editorLargestWork = request;
            Find<Grid>("EditorPage").Visibility = Visibility.Collapsed;
            Find<Grid>("EditorLargestPage").Visibility = Visibility.Visible;
            Window.AllowDrop = false;
            Find<Button>("EditorLargestBack").Focus();
            Find<TextBlock>("EditorLargestSource").Text = String.Format(Ru,"{0} · выбрано 1 из {1} тел по объёму материала",
                Find<TextBlock>("SurfaceTitle").Text,source.BodyCount);
            Find<TextBlock>("EditorLargestMeasures").Text = "Подготовка модели…";
            Find<TextBlock>("EditorLargestStatus").Text = "Стенка сохраняется. Для подбора новой толщины вернитесь в редактор.";
            Find<Button>("EditorLargestExport").IsEnabled = false;
            try
            {
                Preview.Scene scene = null;
                var selected = await Task.Run(delegate {
                    var largest = source.WithBodies(new[]{1},Porosity.RegionVolumeMm3(spec,host),token);
                    scene = Preview.PrepareMesh(largest.Mesh,spec,null,token);
                    return largest;
                },token);
                if (closed || request != editorLargestWork) return;
                var view = new Preview();
                view.ShowMesh(scene);
                Find<ContentControl>("EditorLargestViewport").Content = view;
                editorLargest = selected;
                Find<TextBlock>("EditorLargestMeasures").Text = String.Format(Ru,
                    "1 тело · {0:N0} треугольников · {1:0.######} см³ материала · пористость {2:0.##} %",
                    selected.Mesh.Indices.Length/3,selected.MaterialMm3/1000,selected.PorosityPercent);
                Find<TextBlock>("EditorLargestStatus").Text = String.Format(Ru,
                    "Сохранено {0:0.####} % исходного материала. Экспорт запишет показанное тело отдельной моделью.",
                    source.Bodies[0].SharePercent);
                Find<Button>("EditorLargestExport").IsEnabled = true;
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                if (!closed && request == editorLargestWork)
                {
                    Find<TextBlock>("EditorLargestMeasures").Text = "Не удалось подготовить тело.";
                    Find<TextBlock>("EditorLargestStatus").Text = e.Message;
                }
            }
            finally
            {
                if (request == editorLargestWork) editorLargestWork = null;
                request.Dispose();
            }
        }

        void CloseEditorLargest()
        {
            if (editorLargestWork != null) editorLargestWork.Cancel();
            editorLargestWork = null;
            editorLargest = null;
            Find<ContentControl>("EditorLargestViewport").Content = null;
            Find<Button>("EditorLargestExport").IsEnabled = false;
            Find<Grid>("EditorLargestPage").Visibility = Visibility.Collapsed;
            Find<Grid>("EditorPage").Visibility = Visibility.Visible;
            Window.AllowDrop = true;
            Find<Button>("EditorLargestOpen").Focus();
        }

        void ExportEditorLargest()
        {
            if (editorLargest == null) return;
            string title = Find<TextBlock>("SurfaceTitle").Text + " — крупнейшее тело";
            var dialog = StlSaveDialog("Экспорт крупнейшего тела",title);
            if (dialog.ShowDialog(Window) != true) return;
            try { ExportEditorLargestTo(dialog.FileName); }
            catch (Exception e) { Report(e); }
        }

        internal bool ExportEditorLargestTo(string path)
        {
            if (editorLargest == null || stale || !Find<Grid>("EditorLargestPage").IsVisible) return false;
            Geometry.WriteStl(editorLargest.Mesh,path);
            Find<TextBlock>("EditorLargestStatus").Text = "STL сохранён · " + path;
            return true;
        }
    }
}
