using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;

namespace TpmsStudio
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            var application = new Application();
            application.Run(new Studio(args.Length == 1 ? args[0] : null).Window);
        }
    }

    public sealed partial class Studio
    {
        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
        readonly Preview preview = new Preview();
        readonly Grid axes;
        readonly TextBox[] lower = new TextBox[3], upper = new TextBox[3], lengths = new TextBox[3];
        readonly string[] names = {"X", "Y", "Z"};
        readonly TextBlock fromLabel = new TextBlock(), toLabel = new TextBlock(), originLabel = new TextBlock();
        bool planes, quiet, projectChanged, stale = true, closed;
        bool stlMode;
        Plate plate;
        string plateName;
        SurfaceKind selectedKind = SurfaceKind.Gyroid;
        string projectPath;
        CancellationTokenSource job;
        CancellationTokenSource importJob;
        MeshData mesh;
        double? fittedThickness;
        public Window Window { get; private set; }

        public Studio(string initialProject)
        {
            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("TpmsStudio.MainWindow.xaml"))
                Window = (Window)XamlReader.Load(stream);
            var assembly = Assembly.GetExecutingAssembly();
            var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            Find<TextBlock>("AppName").ToolTip = "TPMS Studio " +
                (version == null ? assembly.GetName().Version.ToString() : version.InformationalVersion);
            var desktop = SystemParameters.WorkArea;
            Window.MinWidth = Math.Min(Window.MinWidth, desktop.Width);
            Window.MinHeight = Math.Min(Window.MinHeight, desktop.Height);
            Window.Width = Math.Min(Window.Width, desktop.Width);
            Window.Height = Math.Min(Window.Height, desktop.Height);
            axes = Find<Grid>("AxisGrid");
            Find<ContentControl>("ViewportHost").Content = preview;
            SetupAxes();
            SetupCatalog();
            SetupAdvisor();
            SetupGrading();
            SetupRemovedInspector();
            SetupPathInspector();
            SetupPoreInspector();
            SetupRefinementComparison();
            SetupFamilyComparison();
            SetupEditorBodies();
            Find<Button>("BuildButton").Click += async delegate { await BuildAsync(); };
            Find<Button>("CancelBuildButton").Click += delegate { RequestBuildCancellation(); };
            Find<Button>("SaveButton").Click += delegate { SaveProject(false); };
            Find<Button>("OpenButton").Click += delegate { OpenProject(); };
            Find<Button>("ImportButton").Click += delegate { ChoosePlate(); };
            Find<Button>("CancelImportButton").Click += delegate { CancelImport(); };
            Find<Button>("SelectPlate").Click += delegate { ChoosePlate(); };
            Find<Button>("ExportButton").Click += delegate { Export(); };
            Find<Button>("ExportButton").IsEnabled = false;
            Find<Button>("ViewIso").Click += delegate { preview.SetView("iso"); };
            Find<Button>("ViewTop").Click += delegate { preview.SetView("top"); };
            Find<Button>("ViewFront").Click += delegate { preview.SetView("front"); };
            var bounds = Find<CheckBox>("BoundsCheck");
            bounds.Click += delegate { preview.SetBoundsVisible(bounds.IsChecked == true); };
            foreach (string key in new[] {"Low","Mid","High"})
                Find<RadioButton>(key).Checked += delegate { Edited(); };
            var refine = Find<CheckBox>("LocalRefinement");
            refine.Checked += delegate { Edited(); };
            refine.Unchecked += delegate { Edited(); };
            Find<RadioButton>("Planes").Checked += delegate { SwitchMode(true); };
            Find<RadioButton>("Dimensions").Checked += delegate { SwitchMode(false); };
            Find<RadioButton>("StlMode").Checked += delegate {
                if (quiet) return;
                stlMode = true;
                Edited();
                if (plate == null) { Banner("Выберите STL детали"); SetStatus("Загрузите замкнутую деталь в формате STL."); }
            };
            Find<TextBox>("Period").TextChanged += delegate { Edited(); };
            Find<TextBox>("Thickness").TextChanged += delegate { Edited(); };
            Find<TextBox>("TargetPercent").TextChanged += delegate { Edited(); };
            var singleBody = Find<CheckBox>("SingleBodyMode");
            singleBody.Checked += delegate { Edited(); };
            singleBody.Unchecked += delegate { Edited(); };
            foreach (string mode in new[] {"WallMode","PorosityMode"})
                Find<RadioButton>(mode).Checked += delegate {
                    if (quiet) return;
                    quiet=true; try { PrepareDepthDomain(); } finally { quiet=false; }
                    Edited();
                };
            Window.PreviewKeyDown += OnKeyDown;
            Window.AllowDrop = true;
            Window.PreviewDragOver += delegate(object sender, DragEventArgs e) {
                e.Effects = importJob != null || DroppedStl(e.Data) == null ? DragDropEffects.None : DragDropEffects.Copy;
                e.Handled = true;
            };
            Window.PreviewDrop += async delegate(object sender, DragEventArgs e) {
                string path = DroppedStl(e.Data);
                if (path != null) { e.Handled = true; await ImportAndBuild(path); }
            };
            Window.Closing += OnClosing;
            Window.Closed += delegate { closed = true; CancelImport(); CancelJob(); CancelPickWork(); CancelPathWork(); CancelPoreCheck(); ClearRefinementComparison(); ClearFamilyPair(); };
            UpdateHeaders();
            Window.Loaded += async delegate
            {
                if (!String.IsNullOrEmpty(initialProject))
                {
                    if (String.Equals(Path.GetExtension(initialProject), ".stl", StringComparison.OrdinalIgnoreCase))
                    {
                        await ImportAndBuild(initialProject);
                        return;
                    }
                    try { if (!await LoadFileAsync(initialProject, null)) return; }
                    catch (Exception e)
                    {
                        if (!closed)
                        {
                            Banner("Проект не открыт");
                            SetStatus("Не удалось открыть «" + Path.GetFileName(initialProject) + "». " + e.Message);
                        }
                        return;
                    }
                }
                if (!closed) await BuildAsync();
            };
        }

        T Find<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        string Group { get { return (string)Find<ComboBox>("Category").SelectedItem ?? Catalog.All; } }
        void SetupCatalog()
        {
            var selector = Find<ComboBox>("Category");
            selector.ItemsSource = Catalog.Groups;
            selector.SelectedIndex = 0;
            var families = Find<ComboBox>("SurfaceChoices");
            families.SelectionChanged += delegate(object sender, SelectionChangedEventArgs e) {
                if (quiet || e.AddedItems.Count == 0) return;
                var previous = selectedKind;
                selectedKind = ((KeyValuePair<SurfaceKind,string>)e.AddedItems[0]).Key;
                UpdateNote();
                FamilyEdited(previous);
            };
            quiet = true;
            FilterCatalog(selectedKind);
            quiet = false;
            selector.SelectionChanged += delegate {
                if (quiet) return;
                var before = selectedKind;
                quiet = true;
                try { FilterCatalog(before); } finally { quiet = false; }
                if (before != selectedKind) FamilyEdited(before, true);
                else { projectChanged = true; UpdateHeaders(); }
            };
            Find<Button>("CatalogSource").Click += delegate {
                try {
                    Process.Start(new ProcessStartInfo(Catalog.Source(selectedKind, Group)) { UseShellExecute = true });
                }
                catch (Exception e) { Report(e); }
            };
        }
        void FilterCatalog(SurfaceKind prefer)
        {
            var supported = Catalog.ForGroup(Group);
            var families = Find<ComboBox>("SurfaceChoices");
            families.ItemsSource = Array.ConvertAll(supported, kind => {
                string name = Catalog.Name(kind), russian = Catalog.RussianName(kind);
                return new KeyValuePair<SurfaceKind,string>(kind, russian == name ? name : russian + " · " + name);
            });
            Find<TextBlock>("CatalogCount").Text = String.Format(Ru, "{0} из {1}", supported.Length, Catalog.ForGroup(Catalog.All).Length);
            Find<TextBlock>("CatalogGroupHint").Text = Catalog.GroupGuide(Group);
            selectedKind = Array.IndexOf(supported,prefer) >= 0 ? prefer : supported[0];
            families.SelectedValue = selectedKind;
            UpdateNote();
        }
        void UpdateNote()
        {
            Find<TextBlock>("CatalogNote").Text = Catalog.Note(selectedKind, Group);
            Find<TextBlock>("CatalogGuide").Text = Catalog.Guide(selectedKind, Group);
            Find<Button>("CatalogSource").ToolTip = Catalog.Source(selectedKind, Group);
        }

        static string DroppedStl(IDataObject data)
        {
            if (!data.GetDataPresent(DataFormats.FileDrop)) return null;
            var paths = data.GetData(DataFormats.FileDrop) as string[];
            return paths != null && paths.Length == 1 && String.Equals(Path.GetExtension(paths[0]), ".stl",
                StringComparison.OrdinalIgnoreCase) ? paths[0] : null;
        }
        async void ChoosePlate()
        {
            var dialog = new OpenFileDialog {Title = "Выбрать замкнутую деталь", Filter = "Деталь STL (*.stl)|*.stl"};
            if (dialog.ShowDialog(Window) == true) await ImportAndBuild(dialog.FileName);
        }
        async Task<bool> ImportAndBuild(string path)
        {
            if (importJob != null || closed) return false;
            if (job != null)
            {
                CancelJob();
                Find<Button>("BuildButton").IsEnabled = true;
                Find<Button>("ExportButton").IsEnabled = mesh != null && !stale;
                Banner(stale ? "Постройте модель по текущим параметрам" : null);
            }
            var request = new CancellationTokenSource();
            var token = request.Token;
            importJob = request;
            SetImportBusy(true);
            SetStatus("Чтение STL и проверка замкнутости детали…");
            try
            {
                Preview.Scene source = null;
                var imported = await Task.Run(delegate {
                    var body = Plate.ReadStl(path, token);
                    source = Preview.PrepareSource(body, token);
                    return body;
                }, token);
                token.ThrowIfCancellationRequested();
                if (closed) return false;
                bool firstDepthFit = ByDepth && pendingDepthFit.Contains(activeDraft);
                ResetDepthBody(null);
                plate = imported;
                plateName = Path.GetFileName(path);
                quiet = true;
                try { stlMode = true; Find<RadioButton>("StlMode").IsChecked = true; }
                finally { quiet = false; }
                Edited();
                ShowSource(source);
                if (ByDepth)
                {
                    if (firstDepthFit) pendingDepthFit.Add(activeDraft);
                    Find<CheckBox>("DepthPick").IsChecked=true;
                    SyncDepthPicker();
                    Banner("Выберите участок на поверхности STL");
                }
            }
            catch (OperationCanceledException)
            {
                if (!closed) SetStatus("Импорт STL отменён.");
                return false;
            }
            catch (Exception e) { if (!closed) Report(e); return false; }
            finally
            {
                importJob = null;
                request.Dispose();
                if (!closed) SetImportBusy(false);
            }
            if (!ByDepth) await BuildAsync();
            return true;
        }
        void SetImportBusy(bool busy)
        {
            Find<Border>("CommandBar").IsEnabled = !busy;
            Find<Grid>("EditorArea").IsEnabled = !busy;
            var cancel = Find<Button>("CancelImportButton");
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            cancel.IsEnabled = busy;
        }
        void CancelImport()
        {
            if (importJob == null) return;
            importJob.Cancel();
            if (closed) return;
            Find<Button>("CancelImportButton").IsEnabled = false;
            SetStatus("Отмена импорта STL…");
        }
        static string Number(double n) { return n.ToString("R", Ru); }
        static double ReadNumber(TextBox box, string name, bool focus = true)
        {
            double value;
            string raw = box.Text.Trim().Replace(',', '.');
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
                Double.IsNaN(value) || Double.IsInfinity(value))
            {
                if (focus) { box.BringIntoView(); box.Focus(); box.SelectAll(); }
                throw new ArgumentException("Введите число в поле «" + name + "».");
            }
            return value;
        }

        void Add(UIElement element, int row, int col, int span)
        {
            Grid.SetRow(element, row); Grid.SetColumn(element, col); Grid.SetColumnSpan(element, span);
            axes.Children.Add(element);
        }

        void SetupAxes()
        {
            axes.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(26)});
            axes.ColumnDefinitions.Add(new ColumnDefinition());
            axes.ColumnDefinitions.Add(new ColumnDefinition {Width = new GridLength(8)});
            axes.ColumnDefinitions.Add(new ColumnDefinition());
            for (int r = 0; r < 5; r++) axes.RowDefinitions.Add(new RowDefinition {Height = GridLength.Auto});
            fromLabel.Style = toLabel.Style = (Style)Window.FindResource("Label");
            Add(fromLabel, 0, 1, 1); Add(toLabel, 0, 3, 1);
            for (int i = 0; i < 3; i++)
            {
                Add(new TextBlock {Text = names[i], FontFamily = new FontFamily("Consolas"), FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(new[] {"#99482F", "#267A60", "#3B6F9C"}[i])),
                    VerticalAlignment = VerticalAlignment.Center}, i+1, 0, 1);
                string length = new[] {"32","24","8"}[i];
                lower[i] = AxisField("0", "От", i);
                upper[i] = AxisField(length, "До", i);
                lengths[i] = AxisField(length, "Размер", i);
                Add(lengths[i], i+1, 1, 3);
                Add(lower[i], i+1, 1, 1); Add(upper[i], i+1, 3, 1);
            }
            originLabel.Style = (Style)Window.FindResource("Caption");
            originLabel.Margin = new Thickness(0, 4, 0, 0);
            originLabel.TextWrapping = TextWrapping.Wrap;
            Add(originLabel, 4, 0, 4);
        }

        TextBox AxisField(string text, string title, int axis)
        {
            var box = new TextBox {Text = text, Margin = new Thickness(0,0,0,4)};
            AutomationProperties.SetName(box, title + " " + names[axis] + ", мм");
            box.TextChanged += delegate { Edited(); };
            return box;
        }

        void SwitchMode(bool next)
        {
            if (quiet || (!stlMode && planes == next)) return;
            bool leavingPlate = stlMode;
            quiet = true;
            try
            {
                double[] converted = new double[3];
                if (planes != next) for (int i = 0; i < 3; i++)
                {
                    double start = ReadNumber(lower[i], names[i] + " от");
                    converted[i] = next ? start + ReadNumber(lengths[i], names[i]) : ReadNumber(upper[i], names[i] + " до") - start;
                }
                if (planes != next)
                    for (int i = 0; i < 3; i++) (next ? upper[i] : lengths[i]).Text = Number(converted[i]);
                planes = next; stlMode = false;
                projectChanged = true;
                UpdateHeaders();
            }
            catch (Exception e)
            {
                Find<RadioButton>(stlMode ? "StlMode" : (planes ? "Planes" : "Dimensions")).IsChecked = true;
                SetStatus(e.Message);
            }
            finally { quiet = false; }
            if (leavingPlate && !stlMode) Edited();
        }

        void UpdateHeaders()
        {
            bool fit = ByPorosity;
            Find<StackPanel>("PorosityInput").Visibility = fit ? Visibility.Visible : Visibility.Collapsed;
            Find<CheckBox>("SingleBodyMode").Visibility = Visible(fit);
            Find<StackPanel>("WallInput").Visibility = fit || Spatial ? Visibility.Collapsed : Visibility.Visible;
            UpdateGradingControls();
            var hint = Find<TextBlock>("FitHint");
            hint.Visibility = fit ? Visibility.Visible : Visibility.Collapsed;
            hint.Text = fittedThickness.HasValue
                ? "Подобранная стенка · " + fittedThickness.Value.ToString("G6", Ru) + " мм"
                : BySingleBody ? "При каждой проверке остаётся крупнейшее тело. Пористость считают по оставшемуся материалу и всему объёму детали."
                : "Толщина стенки будет подобрана при построении.";
            fromLabel.Text = planes ? "От, мм" : "Размер, мм";
            axes.Visibility = stlMode ? Visibility.Collapsed : Visibility.Visible;
            Find<StackPanel>("PlatePanel").Visibility = stlMode ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("PlateLabel").Text = plate == null ? "Деталь из STL" : plateName;
            Find<TextBlock>("PlateDetails").Text = plate == null
                ? "Выберите замкнутую треугольную сетку в миллиметрах или перетащите STL в окно."
                : String.Format(Ru,"{0:G5} × {1:G5} × {2:G5} мм · {3}",
                    plate.XMax-plate.XMin, plate.YMax-plate.YMin, plate.ZMax-plate.ZMin,
                    plate.IsSolid ? "Объёмная деталь" : "Плоская призматическая деталь");
            if (stlMode)
            {
                double period;
                string raw = Find<TextBox>("Period").Text.Trim().Replace(',', '.');
                string step = double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out period) &&
                    period >= 0.1 && period <= 200
                    ? "Номинальный шаг сетки " + (period / Samples()).ToString("G4", Ru) + " мм. " : "";
                Find<TextBlock>("StlResolution").Text = step +
                    "На вогнутых стенках граница решётки может отступать внутрь детали. Величина зазора зависит от шага сетки.";
            }
            Find<Button>("SelectPlate").Content = plate == null ? "Выбрать STL…" : "Заменить STL…";
            toLabel.Text = planes ? "До, мм" : "";
            for (int i = 0; i < 3; i++)
            {
                upper[i].Visibility = lower[i].Visibility = planes ? Visibility.Visible : Visibility.Collapsed;
                lengths[i].Visibility = planes ? Visibility.Collapsed : Visibility.Visible;
            }
            originLabel.Text = planes ? "X задаёт плоскости YZ, Y — XZ, Z — XY." :
                "Начало (X, Y, Z)  ·  " + lower[0].Text + " / " + lower[1].Text + " / " + lower[2].Text + " мм";
            bool local = Find<CheckBox>("LocalRefinement").IsChecked == true;
            Find<TextBlock>("QualityHint").Text = (local ? "Отсчётов на период при уточнении · " : "Отсчётов на период · ") + Samples();
            var localHint = Find<TextBlock>("LocalRefinementHint");
            localHint.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
            localHint.Text = "У стенок TPMS и границы детали шаг уменьшается до выбранной детализации. Однородные участки материала и пустот остаются крупными.";
            string title = projectPath == null ? "Новый проект" : Path.GetFileName(projectPath);
            Find<TextBlock>("ProjectLabel").Text = title + (projectChanged ? " *" : "");
            Window.Title = title + (projectChanged ? " *" : "") + " — TPMS Studio";
        }

        int Samples() { return Find<RadioButton>("High").IsChecked == true ? 24 : Find<RadioButton>("Low").IsChecked == true ? 12 : 16; }

        void ShowRefinementReport(MeshData built, Spec spec = null)
        {
            var report = Find<TextBlock>("RefinementReport");
            var stats = built == null ? null : built.Refinement;
            report.Visibility = stats == null ? Visibility.Collapsed : Visibility.Visible;
            report.Text = stats == null ? "" : String.Format(Ru,
                "Уточнено {0:N0} из {1:N0} блоков · {2:N0} мелких ячеек.\nБазовый шаг до {3:G4} мм, целевой {4:G4} мм. Минимальный фактический шаг {5:G4} мм.",
                stats.RefinedCells, stats.BaseCells, stats.FineCells, stats.BaseStepMm, spec.Period / spec.Samples, stats.MinStepMm);
        }
        bool ByPorosity { get { return Find<RadioButton>("PorosityMode").IsChecked == true; } }
        bool BySingleBody { get { return ByPorosity && Find<CheckBox>("SingleBodyMode").IsChecked == true; } }
        double? ReadTarget()
        {
            if (!ByPorosity) return null;
            double target = ReadNumber(Find<TextBox>("TargetPercent"), "Пористость");
            Porosity.ValidateTarget(target);
            return target;
        }
        Spec ReadSpec() { return ReadSpecFields(true); }
        double InactiveWall(double period)
        {
            if (ByPorosity && fittedThickness.HasValue) return fittedThickness.Value;
            double previous;
            if (TryValue(Find<TextBox>("Thickness"), out previous) &&
                previous >= Geometry.MinimumWallMm && previous <= Geometry.MaximumWallFraction * period)
                return previous;
            return Math.Max(Geometry.MinimumWallMm, period / 8);
        }
        Spec ReadRegion(bool focus)
        {
            var lo = new double[3]; var hi = new double[3];
            if (stlMode)
            {
                if (plate == null) throw new ArgumentException("Выберите STL детали.");
                lo = new[] {plate.XMin,plate.YMin,plate.ZMin};
                hi = new[] {plate.XMax,plate.YMax,plate.ZMax};
            }
            else for (int i = 0; i < 3; i++)
            {
                lo[i] = ReadNumber(lower[i], names[i] + " от", focus);
                hi[i] = planes ? ReadNumber(upper[i], names[i] + " до", focus) : lo[i] + ReadNumber(lengths[i], names[i], focus);
                if (hi[i] <= lo[i]) throw new ArgumentException("Размер по оси " + names[i] + " должен быть положительным.");
            }
            return new Spec {
                Kind = selectedKind,
                XMin = lo[0], YMin = lo[1], ZMin = lo[2], XMax = hi[0], YMax = hi[1], ZMax = hi[2], Samples = Samples(),
                LocalRefinement = Find<CheckBox>("LocalRefinement").IsChecked == true
            };
        }
        Spec ReadSpecFields(bool focus)
        {
            var s = ReadRegion(focus);
            s.Period = ReadNumber(Find<TextBox>("Period"), "Период", focus);
            s.Thickness = ByPorosity || Spatial ? InactiveWall(s.Period) : ReadNumber(Find<TextBox>("Thickness"), "Стенка", focus);
            Geometry.Validate(s);
            return s;
        }

        void SetStatus(string message)
        {
            var block = Find<TextBlock>("Status");
            block.Text = message; block.ToolTip = message;
        }
        void Banner(string message)
        {
            Find<TextBlock>("StateText").Text = message;
            Find<Border>("StateBanner").Visibility = String.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }
        void ShowSource(Preview.Scene source)
        {
            ClearEditorBodies();
            Find<TextBlock>("SingleBodySummary").Visibility = Visibility.Collapsed;
            ShowRefinementReport(null);
            ClearGradeReport();
            mesh = null;
            stale = true;
            if (job == null) SetBuildBusy(false);
            preview.ShowMesh(source);
            preview.ResetView();
            var bounds = Find<CheckBox>("BoundsCheck");
            bounds.Content = "Границы";
            bounds.ToolTip = "Показать габариты исходной детали";
            Find<Button>("ExportButton").IsEnabled = false;
            Find<TextBlock>("SurfaceTitle").Text = source == null ? "" : "Исходная STL-деталь";
            Find<TextBlock>("SizeStat").Text = source == null ? "—" :
                String.Format(Ru, "{0:G5} × {1:G5} × {2:G5}", source.Size.X, source.Size.Y, source.Size.Z);
            foreach (string name in new[] { "FacesStat", "VolumeStat", "PorosityStat" })
                Find<TextBlock>(name).Text = "—";
        }
        void CancelJob()
        {
            if (job == null) return;
            job.Cancel(); job = null;
            if (!closed) SetBuildBusy(false);
        }
        void SetBuildBusy(bool busy)
        {
            var build = Find<Button>("BuildButton");
            build.IsEnabled = !busy;
            build.Visibility = Visible(!busy);
            build.Content = stale && mesh != null ? "Обновить модель" : "Построить модель";
            var cancel = Find<Button>("CancelBuildButton");
            cancel.Visibility = Visible(busy);
            cancel.Content = "Отменить построение";
            cancel.IsEnabled = busy;
        }
        void RequestBuildCancellation()
        {
            if (job == null || job.IsCancellationRequested) return;
            job.Cancel();
            var cancel = Find<Button>("CancelBuildButton");
            cancel.IsEnabled = false;
            cancel.Content = "Остановка…";
            Banner("Остановка построения…");
            SetStatus("Остановка построения…");
        }
        void Edited()
        {
            if (quiet) return;
            ClearEditorBodies();
            Find<TextBlock>("SingleBodySummary").Visibility = Visibility.Collapsed;
            ShowRefinementReport(null);
            ClearGradeReport();
            CancelJob(); stale = true; projectChanged = true; fittedThickness = null;
            SetBuildBusy(false);
            Find<Button>("ExportButton").IsEnabled = false;
            UpdateHeaders();
            string builtName = Find<TextBlock>("SurfaceTitle").Text, nextName = ByMorph ? MorphName(selectedKind, morphTo) : Catalog.Name(selectedKind);
            Banner(mesh == null ? "Постройте модель по выбранным параметрам." : builtName == nextName
                ? "Показана предыдущая модель. Нажмите «Обновить модель»." : "В 3D — " + builtName + ". Для " + nextName + " нажмите «Обновить модель».");
            if (preview.IsPicking && ByDepth) Banner("Выбор на исходной поверхности STL");
            SetStatus("Параметры изменены. Для экспорта нажмите «" + Find<Button>("BuildButton").Content + "».");
        }

        async Task BuildAsync()
        {
            if (ByDepth && pickWork!=null) { SetStatus("Дождитесь завершения выбора участка."); return; }
            Spec spec;
            double? target;
            GradedProfile profile;
            MorphProfile morph;
            DepthProfile depth;
            try { target = ReadTarget(); spec = ReadSpec(); profile = ReadGrading(spec); morph = ReadMorph(spec); depth=ReadDepth(spec); }
            catch (Exception e) { Banner(e.Message); SetStatus(e.Message); return; }
            ClearRemovedResult();
            ClearPathDiagnostics();
            ClearPoreModel();
            ClearEditorBodies();
            ShowRefinementReport(null);
            ClearRefinementComparison();
            CancelJob();
            if (ByDepth) StopDepthPicker();
            var request = new CancellationTokenSource();
            var token = request.Token;
            job = request;
            stale = true;
            var timer = Stopwatch.StartNew();
            Plate activePlate = stlMode ? plate : null;
            SetBuildBusy(true);
            bool singleBody = BySingleBody;
            Find<TextBlock>("SingleBodySummary").Visibility = Visibility.Collapsed;
            Find<Button>("ExportButton").IsEnabled = false;
            string progress = depth != null ? "Построение слоёв " + Catalog.Name(spec.Kind) + " по глубине и измерение объёмов…" :
                morph != null ? (morph.BridgeBand ? "Построение связной переходной полосы " : "Калибровка и построение перехода ") + MorphName(morph.FromKind, morph.ToKind) + "…" :
                profile != null ? "Калибровка и построение зон " + Catalog.Name(spec.Kind) + "…" :
                singleBody ? "Подбор толщины по пористости одного связного тела…" :
                target.HasValue ? "Подбор толщины по пористости…" : "Построение сетки…";
            Banner(progress); SetStatus(progress);
            try
            {
                Preview.Scene scene = null;
                GradeSection section = null;
                MorphResult transition = null;
                DepthResult depthResult=null;
                DepthSection depthSection=null;
                FamilyComparisonSample bodies = null;
                string bodyError = null;
                var result = await Task.Run(delegate {
                    PorosityResult built = BuildModel(spec, activePlate, target, profile, morph, depth, singleBody, token,
                                                     out transition, out depthResult);
                    if (depthResult != null)
                    {
                        depthSection=DepthSection.Create(spec, activePlate.BoundaryMesh, depth, depthResult,token);
                    }
                    else if (transition != null)
                    {
                        section = GradeSection.FromMesh(built.Mesh, spec, morph.Axis, new[]{morph.Center}, new[]{morph.Width}, token);
                    }
                    else if (profile != null)
                    {
                        section = GradeSection.FromMesh(built.Mesh, spec, profile.Axis, profile.Centers, profile.Widths, token);
                    }
                    try { bodies = new FamilyComparisonSample(spec.Kind,built,token); }
                    catch (ArgumentException e) { bodyError = e.Message; }
                    scene = Preview.PrepareMesh(built.Mesh, spec, activePlate, token);
                    if (transition != null) Preview.PrepareRemoved(scene,transition.RemovedBodies,token);
                    return built;
                }, token);
                if (closed || request != job) return;
                token.ThrowIfCancellationRequested();
                preview.ShowMesh(scene);
                var bounds = Find<CheckBox>("BoundsCheck");
                bool sourceShape = activePlate != null && activePlate.IsSolid;
                bounds.Content = sourceShape ? "Исходная форма" : "Границы";
                bounds.ToolTip = sourceShape ? "Показать оболочку исходной STL-детали" : "Показать границы области";
                preview.SetBoundsVisible(bounds.IsChecked == true);
                mesh = result.Mesh; stale = false;
                ShowRefinementReport(mesh,spec);
                if (section != null) ShowGradeReport(profile, morph, transition, result.Grading, section, spec.Period);
                if (depthSection!=null) ShowDepthReport(depth,depthResult,depthSection);
                SetRemovedResult(scene);
                if (morph != null) SetPathModel(spec,morph);
                SetPoreModel(spec,activePlate,morph);
                SetRefinementComparison(spec,activePlate,target,profile,morph,depth,result,transition);
                if (target.HasValue)
                {
                    fittedThickness = result.ThicknessMm;
                    quiet = true;
                    try { Find<TextBox>("Thickness").Text = Number(result.ThicknessMm); }
                    finally { quiet = false; }
                    UpdateHeaders();
                }
                Find<TextBlock>("SurfaceTitle").Text = morph != null ? MorphName(morph.FromKind, morph.ToKind) : Catalog.Name(spec.Kind);
                Find<TextBlock>("SizeStat").Text = String.Format(Ru, "{0:G5} × {1:G5} × {2:G5}", spec.XMax-spec.XMin, spec.YMax-spec.YMin, spec.ZMax-spec.ZMin);
                Find<TextBlock>("FacesStat").Text = (mesh.Indices.Length / 3).ToString("N0", Ru);
                Find<TextBlock>("VolumeStat").Text = result.MaterialCm3.ToString("G4", Ru);
                Find<TextBlock>("PorosityStat").Text = result.Percent.ToString("0.00", Ru) + " %";
                SetEditorBodies(bodies,spec,activePlate,bodyError);
                ShowSingleBodySummary(Find<TextBlock>("SingleBodySummary"),result.SingleBody,result.Percent,result.ThicknessMm);
                Find<Button>("ExportButton").IsEnabled = true;
                Banner(null); SetStatus("Модель готова  ·  " + timer.Elapsed.TotalSeconds.ToString("0.0", Ru) + " с");
            }
            catch (OperationCanceledException)
            {
                if (!closed && request == job)
                {
                    stale = true;
                    Banner(mesh == null ? "Построение отменено." : "Построение отменено. В 3D показана предыдущая модель.");
                    SetStatus("Построение отменено. Можно изменить параметры и повторить расчёт.");
                }
            }
            catch (Exception e)
            {
                if (!closed && request == job) { stale = true; ClearEditorBodies(); Banner(e.Message); SetStatus("Построение не выполнено. " + e.Message); }
            }
            finally
            {
                if (request == job) { job = null; if (!closed) SetBuildBusy(false); }
                request.Dispose();
            }
        }

        const string Filter = "Проект TPMS Studio (*.tpms.json)|*.tpms.json|JSON (*.json)|*.json";
        async void OpenProject()
        {
            var dialog = new OpenFileDialog {Filter = Filter, Title = "Открыть проект"};
            if (dialog.ShowDialog(Window) != true) return;
            try
            {
                if (await LoadFileAsync(dialog.FileName, MayDiscard) && !closed) await BuildAsync();
            }
            catch (Exception e) { if (!closed) Report(e); }
        }
        async void BuildFromCommand() { await BuildAsync(); }

        async Task<bool> LoadFileAsync(string path, Func<bool> confirm)
        {
            try
            {
                var data = await ProjectFile.ReadAfterConfirmationAsync(path, delegate {
                    if (confirm != null && !confirm()) return false;
                    Window.IsEnabled = false;
                    SetStatus("Чтение проекта…");
                    return true;
                });
                if (data == null || closed) return false;
                Plate restoredPlate = null;
                DepthProfile restoredDepth = null;
                var source = await Task.Run(delegate {
                    restoredPlate = data.RestorePlate();
                    restoredDepth = data.RestoreDepth(restoredPlate);
                    return restoredPlate == null ? null : Preview.PrepareSource(restoredPlate);
                });
                if (closed) return false;
                ApplyProject(data, restoredPlate, restoredDepth, Path.GetFullPath(path));
                ShowSource(source);
                return true;
            }
            finally { if (!closed) Window.IsEnabled = true; }
        }
        void ApplyProject(ProjectFile p, Plate restoredPlate, DepthProfile restoredDepth, string path)
        {
            var spec = p.ToSpec();
            CancelJob(); quiet = true;
            try
            {
                planes = p.planeMode;
                ResetDepthBody(restoredDepth);
                plate = restoredPlate; stlMode = plate != null;
                plateName = String.IsNullOrWhiteSpace(p.plateName) ? "Деталь из STL" : p.plateName;
                Find<RadioButton>(stlMode ? "StlMode" : (planes ? "Planes" : "Dimensions")).IsChecked = true;
                Find<ComboBox>("Category").SelectedItem = p.RestoreCategory(spec.Kind);
                FilterCatalog(spec.Kind);
                Find<RadioButton>(p.samplesPerPeriod == 12 ? "Low" : p.samplesPerPeriod == 24 ? "High" : "Mid").IsChecked = true;
                Find<CheckBox>("LocalRefinement").IsChecked = spec.LocalRefinement;
                Find<TextBox>("Period").Text = Number(spec.Period);
                Find<TextBox>("Thickness").Text = Number(spec.Thickness);
                fittedThickness = null;
                var grade = p.RestoreGradient();
                var morph = p.RestoreMorph();
                string singleMode = grade != null || restoredDepth != null ? "GradeMode" :
                    p.targetPorosityPercent.HasValue ? "PorosityMode" : "WallMode";
                Find<RadioButton>(morph != null ? "MorphMode" : singleMode).IsChecked = true;
                Find<CheckBox>("SingleBodyMode").IsChecked = p.singleBodyPorosity;
                RestoreSpatial(grade,morph,restoredDepth);
                Find<TextBox>("TargetPercent").Text = Number(p.targetPorosityPercent.GetValueOrDefault(70));
                for (int i=0; i<3; i++)
                {
                    lower[i].Text = Number(p.min[i]); upper[i].Text = Number(p.max[i]); lengths[i].Text = Number(p.max[i]-p.min[i]);
                }
                stale = true; projectChanged = false; projectPath = path;
                UpdateHeaders();
            }
            finally { quiet = false; }
        }
        bool SaveProject(bool saveAs)
        {
            if (ByDepth && pickWork!=null) {SetStatus("Дождитесь завершения выбора участка.");return false;}
            try
            {
                var spec = ReadSpec();
                double? porosity = ReadTarget();
                var grade = ReadGrading(spec);
                var morph = ReadMorph(spec);
                var depth = ReadDepth(spec);
                string target = projectPath;
                if (target == null || saveAs)
                {
                    var dialog = new SaveFileDialog {Filter = Filter, Title = "Сохранить параметры проекта", DefaultExt = ".tpms.json",
                        FileName = target == null ? "Образец.tpms.json" : Path.GetFileName(target)};
                    if (dialog.ShowDialog(Window) != true) return false;
                    target = dialog.FileName;
                }
                var activePlate = stlMode ? plate : null;
                var data = depth!=null ? ProjectFile.FromDepth(spec,planes,activePlate,plateName,Group,depth) :
                    morph != null ? ProjectFile.FromMorph(spec, planes, activePlate, plateName, Group, morph) :
                    BySingleBody ? ProjectFile.FromSingleBody(spec, planes, activePlate, plateName, Group, porosity.Value) :
                    grade == null ? ProjectFile.FromSpec(spec, planes, activePlate, plateName, Group, porosity) :
                    ProjectFile.FromGradient(spec, planes, activePlate, plateName, Group, grade);
                data.Save(target);
                projectPath = target; projectChanged = false; UpdateHeaders();
                SetStatus("Проект сохранён  ·  " + target); return true;
            }
            catch (Exception e) { Report(e); return false; }
        }
        void Export()
        {
            if (!CanExport) return;
            var dialog = StlSaveDialog("Экспорт модели", Find<TextBlock>("SurfaceTitle").Text);
            if (dialog.ShowDialog(Window) != true) return;
            try { ExportTo(dialog.FileName); }
            catch (Exception e) { Report(e); }
        }
        bool CanExport { get { return !stale && job == null && mesh != null && !preview.IsPicking && !Find<Grid>("EditorLargestPage").IsVisible; } }
        internal bool ExportTo(string path)
        {
            if (!CanExport) return false;
            Geometry.WriteStl(mesh,path);
            SetStatus("STL сохранён  ·  " + path);
            return true;
        }
        bool MayDiscard()
        {
            if (!projectChanged) return true;
            var reply = MessageBox.Show(Window, "Сохранить изменённые параметры проекта?", "TPMS Studio", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            return reply == MessageBoxResult.No || (reply == MessageBoxResult.Yes && SaveProject(false));
        }
        void Report(Exception e)
        {
            SetStatus(e.Message);
            MessageBox.Show(Window, e.Message, "TPMS Studio", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        void OnClosing(object sender, CancelEventArgs e) { if (!MayDiscard()) e.Cancel = true; }
        void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (Find<Grid>("EditorLargestPage").IsVisible)
            {
                if (e.Key == Key.Escape) { CloseEditorLargest(); e.Handled = true; }
                else if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.E)
                {
                    ExportEditorLargest(); e.Handled = true;
                }
                return;
            }
            if (Find<Grid>("PairPage").IsVisible)
            {
                HandlePairKey(e);
                return;
            }
            if (Find<Grid>("AdvisorPage").IsVisible)
            {
                if (e.Key == Key.Escape && Find<ComboBox>("AdvisorFamily").IsDropDownOpen)
                {
                    Find<ComboBox>("AdvisorFamily").IsDropDownOpen = false;
                    e.Handled = true;
                    return;
                }
                if (e.Key == Key.Escape || e.Key == Key.F1) { CloseAdvisor(); e.Handled = true; }
                return;
            }
            if (e.Key == Key.F1 && importJob == null)
            {
                OpenAdvisor(Keyboard.FocusedElement as FrameworkElement);
                e.Handled = true;
                return;
            }
            if (importJob != null)
            {
                if (e.Key == Key.Escape) { CancelImport(); e.Handled = true; }
                return;
            }
            if (inspectingRemoved && e.Key == Key.Escape) { CloseRemovedInspector(); e.Handled=true; return; }
            if (inspectingPath && e.Key == Key.Escape) { ClosePathInspector(); e.Handled=true; return; }
            if (inspectingPores && e.Key == Key.Escape) { ClosePoreInspector(); e.Handled=true; return; }
            if (job != null && e.Key == Key.Escape) { RequestBuildCancellation(); e.Handled = true; return; }
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            switch (e.Key)
            {
                case Key.Enter: if (job == null && Find<ScrollViewer>("ParameterScroll").IsVisible) BuildFromCommand(); break;
                case Key.O: OpenProject(); break;
                case Key.I: ChoosePlate(); break;
                case Key.S: SaveProject((Keyboard.Modifiers & ModifierKeys.Shift) != 0); break;
                case Key.E: Export(); break;
                default: return;
            }
            e.Handled = true;
        }
    }
}
