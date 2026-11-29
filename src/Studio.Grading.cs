using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        // Draft keys 2–4 are porosity zone counts; zero is the distinct family transition.
        sealed class SpatialDraft
        {
            internal int Axis;
            internal string[] Targets, Centers, Widths;
        }
        readonly Dictionary<int, SpatialDraft> spatialDrafts = new Dictionary<int, SpatialDraft>();
        int activeDraft = -1;
        SurfaceKind morphTo = SurfaceKind.Diamond;
        bool connectedBeforeBridge;
        bool ByGrading { get { return Find<RadioButton>("GradeMode").IsChecked == true; } }
        bool ByMorph { get { return Find<RadioButton>("MorphMode").IsChecked == true; } }
        bool Spatial { get { return ByGrading || ByMorph; } }
        int ZoneCount { get { return Find<RadioButton>("Zones2").IsChecked == true ? 2 : Find<RadioButton>("Zones4").IsChecked == true ? 4 : 3; } }
        int GradeAxisIndex { get { return Find<ComboBox>("GradeAxis").SelectedIndex; } }
        TextBox GradeField(string field, int zeroBased) { return Find<TextBox>("Grade" + field + (zeroBased + 1)); }
        static int TargetCount(int layout) { return layout == 0 ? 1 : layout >= 10 ? layout-10 : layout; }
        static int TransitionCount(int layout) { return layout == 0 ? 1 : TargetCount(layout)-1; }

        void SetupGrading()
        {
            SetupDepth();
            SetupMorphFamilies();
            foreach (string key in new[]{"GradeMode","MorphMode","Zones2","Zones3","Zones4","AxisPlacement","DepthPlacement"})
                Find<RadioButton>(key).Checked += delegate {
                    if (quiet || !Spatial) return;
                    quiet = true;
                    try {
                        PrepareDepthDomain();
                        SwitchDraft(ByMorph ? 0 : ZoneCount+(ByDepth ? 10 : 0));
                    }
                    finally { quiet = false; }
                    Edited();
                    SyncDepthPicker();
                };
            for (int i = 0; i < 4; i++) GradeField("Target", i).TextChanged += delegate { Edited(); };
            for (int i = 0; i < 3; i++)
            {
                GradeField("Center", i).TextChanged += delegate { if (!quiet) pendingDepthFit.Remove(activeDraft); Edited(); };
                GradeField("Width", i).TextChanged += delegate { if (!quiet) pendingDepthFit.Remove(activeDraft); Edited(); };
            }
            var axis = Find<ComboBox>("GradeAxis");
            axis.SelectionChanged += delegate (object sender, SelectionChangedEventArgs e) {
                if (quiet || !Spatial) return;
                quiet = true;
                try
                {
                    int previous = e.RemovedItems.Count == 0 ? -1 : axis.Items.IndexOf(e.RemovedItems[0]);
                    if (!MapGradeAxis(previous)) DistributeGrade(activeDraft);
                }
                finally { quiet = false; }
                Edited();
            };
            Find<Button>("GradeFit").Click += delegate {
                quiet = true;
                try { DistributeGrade(activeDraft); } finally { quiet = false; }
                Edited();
            };
            Find<Button>("GradeExample").Click += delegate {
                quiet = true;
                try { SetSpatialExample(); } finally { quiet = false; }
                Edited();
            };
        }

        static string MorphName(SurfaceKind from, SurfaceKind to)
        {
            return Catalog.Name(from) + " → " + Catalog.Name(to);
        }

        static KeyValuePair<SurfaceKind,string>[] FamilyOptions(SurfaceKind? except = null)
        {
            return Catalog.ForGroup(Catalog.All).Where(kind => kind != except)
                .Select(kind => new KeyValuePair<SurfaceKind,string>(kind, Catalog.Name(kind))).ToArray();
        }

        void SetupMorphFamilies()
        {
            var from = Find<ComboBox>("MorphFrom");
            var to = Find<ComboBox>("MorphTo");
            from.ItemsSource = FamilyOptions();
            SyncMorphFamilies();
            from.SelectionChanged += delegate(object sender, SelectionChangedEventArgs e) {
                if (!quiet && e.AddedItems.Count != 0)
                    SetMorphStart(((KeyValuePair<SurfaceKind,string>)e.AddedItems[0]).Key);
            };
            to.SelectionChanged += delegate(object sender, SelectionChangedEventArgs e) {
                if (quiet || e.AddedItems.Count == 0) return;
                morphTo = ((KeyValuePair<SurfaceKind,string>)e.AddedItems[0]).Key;
                Edited();
            };
            Find<Button>("SwapMorphFamilies").Click += delegate { SetMorphStart(morphTo); };
            var connected = Find<CheckBox>("MorphConnectedOnly");
            connected.Checked += delegate { Edited(); };
            connected.Unchecked += delegate { Edited(); };
            var bridge = Find<CheckBox>("MorphBridgeBand");
            RoutedEventHandler bridgeChanged=delegate {
                if (quiet) return;
                quiet=true;
                try
                {
                    if (bridge.IsChecked==true)
                    {
                        connectedBeforeBridge=connected.IsChecked==true;
                        connected.IsChecked=true;
                    }
                    else connected.IsChecked=connectedBeforeBridge;
                }
                finally { quiet=false; }
                Edited();
            };
            bridge.Checked+=bridgeChanged;
            bridge.Unchecked+=bridgeChanged;
        }

        void SyncMorphFamilies()
        {
            Find<ComboBox>("MorphFrom").SelectedValue = selectedKind;
            var to = Find<ComboBox>("MorphTo");
            to.ItemsSource = FamilyOptions(selectedKind);
            to.SelectedValue = morphTo;
        }

        void SetMorphStart(SurfaceKind next)
        {
            bool showAll = Array.IndexOf(Catalog.ForGroup(Group), next) < 0;
            SelectCatalogFamily(next, showAll ? Catalog.All : Group);
            if (showAll) SetStatus("Семейство " + Catalog.Name(next) + " выбрано в подборке «Все структуры». Для обновления постройте модель.");
        }

        void SelectCatalogFamily(SurfaceKind next, string group)
        {
            var previous = selectedKind;
            if (next == previous && group == Group) return;
            quiet = true;
            try
            {
                Find<ComboBox>("Category").SelectedItem = group;
                FilterCatalog(next);
            }
            finally { quiet = false; }
            if (next != previous) FamilyEdited(previous);
            else { projectChanged = true; UpdateHeaders(); }
        }

        void FamilyEdited(SurfaceKind previous, bool changedByGroup = false)
        {
            if (quiet) return;
            if (selectedKind == morphTo) morphTo = previous;
            quiet = true;
            try { SyncMorphFamilies(); } finally { quiet = false; }
            Edited();
            if (changedByGroup)
                SetStatus("В подборке «" + Group + "» выбрано семейство " + Catalog.Name(selectedKind) + ". Для обновления постройте модель.");
        }

        static bool TryValue(TextBox box, out double value)
        {
            return double.TryParse(box.Text.Trim().Replace(',', '.'), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && !double.IsNaN(value) && !double.IsInfinity(value);
        }

        bool TryGradeExtent(int axis, out double min, out double max)
        {
            min = max = 0;
            if (axis < 0 || axis > 2) return false;
            if (stlMode)
            {
                if (plate == null) return false;
                min = axis == 0 ? plate.XMin : axis == 1 ? plate.YMin : plate.ZMin;
                max = axis == 0 ? plate.XMax : axis == 1 ? plate.YMax : plate.ZMax;
            }
            else
            {
                if (!TryValue(lower[axis], out min) || !TryValue(planes ? upper[axis] : lengths[axis], out max)) return false;
                if (!planes) max += min;
            }
            return max > min && !double.IsInfinity(max - min);
        }

        string[] CaptureFields(string name, int count)
        {
            var fields = new string[count];
            for (int i = 0; i < count; i++) fields[i] = GradeField(name, i).Text;
            return fields;
        }
        void PutFields(string name, string[] fields)
        {
            for (int i = 0; i < fields.Length; i++) GradeField(name, i).Text = fields[i];
        }
        void PutValues(string name, double[] values) { PutFields(name, Array.ConvertAll(values, Number)); }
        void SwitchDraft(int layout)
        {
            if (activeDraft == layout) return;
            if (activeDraft >= 0)
                spatialDrafts[activeDraft] = new SpatialDraft { Axis = GradeAxisIndex,
                    Targets = CaptureFields("Target", TargetCount(activeDraft)), Centers = CaptureFields("Center", TransitionCount(activeDraft)),
                    Widths = CaptureFields("Width", TransitionCount(activeDraft)) };
            activeDraft = layout;
            SpatialDraft draft;
            if (spatialDrafts.TryGetValue(layout, out draft))
            {
                Find<ComboBox>("GradeAxis").SelectedIndex = draft.Axis;
                PutFields("Target", draft.Targets);
                PutFields("Center", draft.Centers);
                PutFields("Width", draft.Widths);
            }
            else
            {
                SetDefaultTargets(layout);
                DistributeGrade(layout);
            }
        }
        void SetDefaultTargets(int layout)
        {
            int n = TargetCount(layout);
            for (int i = 0; i < n; i++) GradeField("Target", i).Text = Number(layout == 0 ? 70 : 50 + 30.0 * i / (n - 1));
        }
        void DistributeGrade(int layout)
        {
            double min, max;
            if (layout >= 10)
            {
                if (!depthEstimate.HasValue) { pendingDepthFit.Add(layout); return; }
                min=0; max=depthEstimate.Value;
            }
            else if (!TryGradeExtent(GradeAxisIndex, out min, out max)) return;
            int count = TransitionCount(layout);
            double w = (max - min) / (layout == 0 ? 4 : 3 * TargetCount(layout) - 1);
            for (int i = 0; i < count; i++)
            {
                GradeField("Center", i).Text = Number(layout == 0 ? (min + max) / 2 : min + (2.5 + 3 * i) * w);
                GradeField("Width", i).Text = Number(w);
            }
        }
        bool MapGradeAxis(int previous)
        {
            double oldMin, oldMax, min, max;
            if (!TryGradeExtent(previous, out oldMin, out oldMax) || !TryGradeExtent(GradeAxisIndex, out min, out max)) return false;
            int n = TransitionCount(activeDraft);
            var centers = new double[n];
            var widths = new double[n];
            for (int i = 0; i < n; i++)
                if (!TryValue(GradeField("Center", i), out centers[i]) || !TryValue(GradeField("Width", i), out widths[i])) return false;
            double scale = (max - min) / (oldMax - oldMin);
            for (int i = 0; i < n; i++)
            {
                GradeField("Center", i).Text = Number(min + (centers[i] - oldMin) * scale);
                GradeField("Width", i).Text = Number(widths[i] * scale);
            }
            return true;
        }
        bool ClassicMorphPair { get { return selectedKind == SurfaceKind.Gyroid && morphTo == SurfaceKind.Diamond; } }
        int ExampleLength { get { return ByMorph ? (ClassicMorphPair ? 64 : 40) : 8 * (3 * ZoneCount - 1); } }
        void SetSpatialExample()
        {
            planes = stlMode = false;
            Find<RadioButton>("Dimensions").IsChecked = true;
            for (int i = 0; i < 3; i++)
            {
                lower[i].Text = i == 2 ? "2" : "0";
                lengths[i].Text = i == 0 ? Number(ExampleLength) : "8";
                upper[i].Text = i == 2 ? "10" : lengths[i].Text;
            }
            Find<TextBox>("Period").Text = "8";
            Find<RadioButton>("Mid").IsChecked = true;
            Find<ComboBox>("GradeAxis").SelectedIndex = 0;
            SetDefaultTargets(activeDraft);
            DistributeGrade(activeDraft);
            if (ByMorph && !ClassicMorphPair) GradeField("Width", 0).Text = "12";
        }

        double[] ReadValues(string name, int count, string label, bool focus)
        {
            var values = new double[count];
            for (int i = 0; i < count; i++) values[i] = ReadNumber(GradeField(name, i), label + " " + (i + 1), focus);
            return values;
        }
        GradedProfile ReadGrading(Spec spec, bool focus = true)
        {
            if (!ByGrading || ByDepth) return null;
            int n = ZoneCount;
            var profile = GradedProfile.FromZones((GradingAxis)GradeAxisIndex,
                ReadValues("Target", n, "Пористость плато", focus), ReadValues("Center", n - 1, "Центр перехода", focus),
                ReadValues("Width", n - 1, "Ширина перехода", focus));
            profile.Validate(spec);
            return profile;
        }
        MorphProfile ReadMorph(Spec spec, bool focus = true)
        {
            if (!ByMorph) return null;
            bool bridge=Find<CheckBox>("MorphBridgeBand").IsChecked==true;
            var profile = new MorphProfile { FromKind = spec.Kind, ToKind = morphTo, Axis = (GradingAxis)GradeAxisIndex,
                ConnectedOnly = bridge || Find<CheckBox>("MorphConnectedOnly").IsChecked == true, BridgeBand=bridge,
                TargetPercent = ReadNumber(GradeField("Target", 0), "Целевая пористость перехода", focus),
                Center = ReadNumber(GradeField("Center", 0), "Центр перехода", focus),
                Width = ReadNumber(GradeField("Width", 0), "Полная ширина перехода", focus) };
            profile.Validate(spec);
            return profile;
        }
        void RestoreSpatial(GradedProfile grade, MorphProfile morph, DepthProfile depth)
        {
            connectedBeforeBridge=morph!=null && morph.ConnectedOnly;
            bool bridge=morph!=null && morph.BridgeBand;
            Find<CheckBox>("MorphBridgeBand").IsChecked=bridge;
            Find<CheckBox>("MorphConnectedOnly").IsChecked=bridge || connectedBeforeBridge;
            morphTo = morph != null ? morph.ToKind : selectedKind == SurfaceKind.Diamond ? SurfaceKind.Gyroid : SurfaceKind.Diamond;
            SyncMorphFamilies();
            spatialDrafts.Clear();
            activeDraft = depth != null ? 10+depth.Targets.Length : grade != null ? grade.ZoneCount : morph != null ? 0 : -1;
            Find<RadioButton>(depth == null ? "AxisPlacement" : "DepthPlacement").IsChecked = true;
            Find<RadioButton>("Zones" + (depth != null ? depth.Targets.Length : grade == null ? 3 : grade.ZoneCount)).IsChecked = true;
            Find<ComboBox>("GradeAxis").SelectedIndex = grade != null ? (int)grade.Axis : morph != null ? (int)morph.Axis : 0;
            if (grade != null)
            {
                PutValues("Target", grade.Targets);
                PutValues("Center", grade.Centers);
                PutValues("Width", grade.Widths);
            }
            if (morph != null)
            {
                PutValues("Target", new[] { morph.TargetPercent });
                PutValues("Center", new[] { morph.Center });
                PutValues("Width", new[] { morph.Width });
            }
            if (depth != null)
            {
                PutValues("Target",depth.Targets); PutValues("Center",depth.Centers); PutValues("Width",depth.Widths);
            }
        }
        static Visibility Visible(bool show) { return show ? Visibility.Visible : Visibility.Collapsed; }

        void UpdateGradingControls()
        {
            string name = Catalog.Name(selectedKind);
            Find<RadioButton>("GradeMode").ToolTip = "Две, три или четыре зоны пористости для " + name + ", вдоль оси или от поверхности STL.";
            Find<Grid>("MorphFamilies").Visibility = Visible(ByMorph);
            bool bridge=Find<CheckBox>("MorphBridgeBand").IsChecked==true;
            var connected=Find<CheckBox>("MorphConnectedOnly");
            connected.IsEnabled=!bridge;
            connected.ToolTip=bridge ? "Для соединения материала полосы нужна одна связная деталь. Чтобы изменить этот выбор, снимите флажок полосы."
                : "Сохранить самое крупное по объёму тело, соединяющее оба края перехода. Отдельные фрагменты будут исключены.";
            Find<TextBlock>("MorphConnectedHint").Visibility = Visible(ByMorph && !bridge && connected.IsChecked==true);
            Find<TextBlock>("MorphBridgeHint").Visibility = Visible(ByMorph && bridge);
            var hint = Find<TextBlock>("ModeHint");
            hint.Text = ByMorph ? "От " + Catalog.Name(selectedKind) + " к " + Catalog.Name(morphTo) +
                " вдоль оси " + names[GradeAxisIndex] + ". Пористость в начале и в конце одинакова." :
                ByGrading ? "У каждой зоны свой процент пустот. Между зонами стенка меняется плавно." :
                ByPorosity ? "Пористость показывает, какую часть объёма детали займут пустоты." :
                "Задайте размер повторяющейся ячейки и толщину её стенки.";
            Find<StackPanel>("GradeAxisInput").Visibility = Visible(Spatial && !ByDepth);
            Find<TextBlock>("GradeAxisLabel").Text = ByMorph ? "Ось перехода" : "Ось зон";
            Find<StackPanel>("GradePanel").Visibility = Visible(Spatial);
            Find<StackPanel>("GradePlacementPanel").Visibility = Visible(ByGrading);
            Find<StackPanel>("DepthPanel").Visibility = Visible(ByDepth);
            Find<TextBlock>("TransitionCenterTitle").Text = ByDepth ? "Глубина, мм" : "Центр, мм";
            Find<RadioButton>("Dimensions").IsEnabled = Find<RadioButton>("Planes").IsEnabled = !ByDepth;
            if (!ByDepth && preview.IsPicking) StopDepthPicker();
            if (!Spatial || activeDraft < 0) return;
            int n = TargetCount(activeDraft), m = TransitionCount(activeDraft);
            Find<DockPanel>("ZoneCountPanel").Visibility = Visible(ByGrading);
            Find<TextBlock>("GradeTargetLabel").Text = ByMorph ? "Общая целевая пористость плато, %" : "Пористость плато по порядку, %";
            Find<TextBlock>("GradeRow1").Text = ByMorph ? "Переход" : "Переход 1–2";
            for (int i = 0; i < 4; i++) GradeField("Target", i).Visibility = Visible(i < n);
            for (int i = 0; i < 3; i++)
            {
                var visibility = Visible(i < m);
                GradeField("Center", i).Visibility = GradeField("Width", i).Visibility = Find<TextBlock>("GradeRow" + (i + 1)).Visibility = visibility;
            }
            var example = Find<Button>("GradeExample");
            example.Visibility = Visible(!ByDepth);
            example.Content = "Заменить форму бруском " + ExampleLength + " × 8 × 8 мм";
            example.ToolTip = "Заменяет текущую область бруском по X для " + (ByMorph ? MorphName(selectedKind, morphTo) : name) +
                ". Период 8 мм, средняя детализация." + (ByMorph
                    ? " Цель 70 %, центр " + (ExampleLength / 2) + " мм, полная ширина " + (ClassicMorphPair ? 16 : 12) + " мм."
                    : " Задаёт стандартные цели этого режима.");
            Find<Button>("GradeFit").Content = ByMorph ? "Разместить переход по текущей длине" : "Разместить зоны по текущей длине";
            if (ByDepth) UpdateDepthControls();
            else UpdateSpan();
        }

        void UpdateSpan()
        {
            var bands = Find<Grid>("GradeBands");
            var hint = Find<TextBlock>("GradeSpan");
            hint.ClearValue(TextBlock.ForegroundProperty);
            bands.Children.Clear();
            bands.ColumnDefinitions.Clear();
            double min, max;
            bool extent = TryGradeExtent(GradeAxisIndex, out min, out max);
            Find<Button>("GradeFit").IsEnabled = extent;
            if (!extent)
            {
                hint.Text = "Задайте габариты или импортируйте STL для размещения переходов.";
                return;
            }
            try
            {
                var spec = ReadSpecFields(false);
                var grade = ReadGrading(spec, false);
                var morph = ReadMorph(spec, false);
                double[] bounds = grade != null ? GradeSection.StopsFor(min, max, grade.Centers, grade.Widths) :
                    GradeSection.StopsFor(min, max, new[] { morph.Center }, new[] { morph.Width });
                var plateaus = new List<string>();
                for (int i = 0; i < bounds.Length - 1; i++)
                {
                    double w = bounds[i + 1] - bounds[i];
                    if (i % 2 == 0) plateaus.Add(Measure(w, "G4"));
                    bands.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w, GridUnitType.Star) });
                    var segment = new Border { Background = GradeChart.BandBrush(i) };
                    Grid.SetColumn(segment, i);
                    bands.Children.Add(segment);
                }
                hint.Text = String.Format(Ru, "{0} от {1:G5} до {2:G5} мм. Длины плато: {3} мм.", names[GradeAxisIndex], min, max, String.Join(" / ", plateaus));
                if (grade != null) grade.ValidateResolution(spec, stlMode ? plate : null);
                else morph.ValidateResolution(spec, stlMode ? plate : null);
                for (int i = 0; i < bounds.Length - 1; i += 2)
                    if (bounds[i + 1] - bounds[i] < spec.Period)
                    {
                        hint.Text += " Одно из плато короче периода.";
                        break;
                    }
            }
            catch (ArgumentException ex)
            {
                hint.Text = ex.Message;
                hint.Foreground = Brushes.SaddleBrown;
            }
        }
        void ClearGradeReport()
        {
            ClearRefinementComparison();
            ClearPoreModel();
            ClearPathDiagnostics();
            ClearRemovedResult();
            Find<Border>("GradeReportPanel").Visibility = Visibility.Collapsed;
            Find<ContentControl>("GradeChartHost").Content = null;
        }
        static string Measure(double value, string format) { return double.IsNaN(value) ? "—" : value.ToString(format, Ru); }
        static string Measures(double[] values, string format) { return String.Join(" / ", Array.ConvertAll(values, v => Measure(v, format))); }
        void ShowGradeReport(GradedProfile grade, MorphProfile morph, MorphResult transition, GradedReport report, GradeSection section, double period)
        {
            string labels = morph != null ? MorphName(morph.FromKind, morph.ToKind) + " · общая цель " + Measure(morph.TargetPercent, "G4") :
                Catalog.Name(selectedKind) + " · плато 1–" + grade.ZoneCount + " · цели " + Measures(grade.Targets, "G4");
            string summary = labels + " % · по сетке " + Measures(report.PlateauPercent, "0.00") + " %" +
                "\nНоминальная стенка, мм  " + Measures(report.ThicknessMm, "0.###");
            if (transition != null)
            {
                summary += " · Пористость перехода " + Measure(transition.TransitionPercent, "0.00") + " %";
                if (!double.IsNaN(transition.MaxTransitionWindowError))
                    summary += " · Макс. отклонение в окне " + Measure(transition.MaxTransitionWindowError, "0.00") + " п. п.";
                else
                    summary += " · В полосе нет полного окна с объёмом детали.";
                if (morph.ConnectedOnly)
                    summary += String.Format(Ru, "\nТел до отбора — {0}, в готовом STL — {1}. Исключено тел — {2}, их объём — {3:G5} мм³.",
                        transition.MaterialBodiesBefore, transition.MaterialBodiesAfter,
                        transition.MaterialBodiesBefore - transition.MaterialBodiesAfter, transition.RemovedVolumeMm3);
                else
                    summary += String.Format(Ru, "\nЧисло тел в готовом STL — {0}.", transition.MaterialBodiesAfter);
                if (transition.BoundaryComponents > 1)
                    summary += String.Format(Ru, " Оболочек поверхности — {0}, из них соединяют оба плато — {1}.",
                        transition.BoundaryComponents, transition.BridgingComponents);
                if (morph.BridgeBand)
                    summary+=String.Format(Ru,"\nПолоса без плато: тел до соединения — {0}, после — {1}. Добавлено перемычек — {2}, объём добавленного материала — {3:G5} мм³.",
                        transition.BandBodiesBefore,transition.BandBodiesAfter,transition.BandBridgeCount,transition.BandAddedVolumeMm3);
            }
            Find<TextBlock>("GradeReportText").Text = summary;
            Find<Expander>("ProfileExpander").Header="Продольный срез и профиль пористости";
            var host=Find<ContentControl>("GradeChartHost"); host.Height=158;
            host.Content = new GradeChart(section, report, period);
            Find<Border>("GradeReportPanel").Visibility = Visibility.Visible;
        }
    }
}
