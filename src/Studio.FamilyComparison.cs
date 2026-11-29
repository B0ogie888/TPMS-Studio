using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        FamilyComparisonResult pairResult;
        Preview[] pairPreviews;
        CancellationTokenSource pairBuildWork;
        bool pairFromAdvisor, changingPairInputs, matchingPairViews;

        void SetupFamilyComparison()
        {
            Find<Button>("EditorPairOpen").Click += delegate { OpenFamilyPair(false); };
            Find<Button>("AdvisorPairOpen").Click += delegate { OpenFamilyPair(true); };
            Find<Button>("PairBack").Click += delegate { CloseFamilyPair(); };
            Find<Button>("PairBuild").Click += async delegate { await BuildFamilyPair(); };
            Find<Button>("PairCancel").Click += delegate { StopPairBuild(); };
            Find<ComboBox>("PairFirst").SelectionChanged += delegate(object sender, SelectionChangedEventArgs e) {
                if (changingPairInputs || e.AddedItems.Count == 0) return;
                var first = ((KeyValuePair<SurfaceKind,string>)e.AddedItems[0]).Key;
                var second = (SurfaceKind)Find<ComboBox>("PairSecond").SelectedValue;
                var previous = ((KeyValuePair<SurfaceKind,string>)e.RemovedItems[0]).Key;
                changingPairInputs = true;
                try { SetPairAlternatives(first, second == first ? previous : second); }
                finally { changingPairInputs = false; }
                PairInputsEdited();
            };
            Find<ComboBox>("PairSecond").SelectionChanged += delegate { PairInputsEdited(); };
            Find<TextBox>("PairPeriod").TextChanged += delegate { PairInputsEdited(); };
            Find<TextBox>("PairTarget").TextChanged += delegate { PairInputsEdited(); };
            var singleBody = Find<CheckBox>("PairSingleBody");
            singleBody.Checked += delegate { PairInputsEdited(); };
            singleBody.Unchecked += delegate { PairInputsEdited(); };
            SetupPairPores();
            SetupPairBodies();
            SetupPairExports("PairExportA","PairExportB");
        }

        static KeyValuePair<SurfaceKind,string>[] PairChoices(IEnumerable<SurfaceKind> kinds)
        {
            return kinds.Select(k => new KeyValuePair<SurfaceKind,string>(k, Catalog.Name(k))).ToArray();
        }

        void SetPairChoices(SurfaceKind first, SurfaceKind second)
        {
            var families = Catalog.ForGroup(Catalog.All);
            var a = Find<ComboBox>("PairFirst");
            if (a.ItemsSource == null) a.ItemsSource = PairChoices(families);
            a.SelectedValue = first;
            SetPairAlternatives(first,second);
        }

        void SetPairAlternatives(SurfaceKind first, SurfaceKind second)
        {
            var b = Find<ComboBox>("PairSecond");
            b.ItemsSource = PairChoices(Catalog.ForGroup(Catalog.All).Where(k => k != first));
            b.SelectedValue = second;
        }

        void OpenFamilyPair(bool fromAdvisor)
        {
            if (importJob != null) return;
            pairFromAdvisor = fromAdvisor;
            var selected = selectedKind;
            var candidates = Catalog.ForGroup(Group);
            if (fromAdvisor)
            {
                var item = Find<StackPanel>("AdvisorDetail").DataContext as ComparisonCase;
                if (item == null) return;
                selected = (SurfaceKind)Find<ComboBox>("AdvisorFamily").SelectedValue;
                candidates = item.Families;
            }
            var alternate = !fromAdvisor && ByMorph ? morphTo : candidates.First(k => k != selected);
            changingPairInputs = true;
            try
            {
                SetPairChoices(selected,alternate);
                Find<TextBox>("PairPeriod").Text = Find<TextBox>("Period").Text;
                Find<TextBox>("PairTarget").Text = ByMorph ? GradeField("Target",0).Text :
                    ByPorosity ? Find<TextBox>("TargetPercent").Text : "70";
                Find<CheckBox>("PairSingleBody").IsChecked = BySingleBody;
            }
            finally { changingPairInputs = false; }
            Find<Grid>(fromAdvisor ? "AdvisorPage" : "EditorPage").Visibility = Visibility.Collapsed;
            Find<Grid>("PairPage").Visibility = Visibility.Visible;
            Find<Button>("PairBack").Content = fromAdvisor ? "Вернуться в справку" : "Вернуться в редактор";
            Window.AllowDrop = false;
            ClearFamilyPair();
            var domain = Find<TextBlock>("PairDomain");
            try
            {
                var region = ReadRegion(false);
                string shape = stlMode ? "STL · " + plateName : planes ? "Область между плоскостями" : "Брусок";
                domain.Text = String.Format(Ru, "{0}   ·   {1:0.###} × {2:0.###} × {3:0.###} мм   ·   {4} отсчётов на период{5}",
                    shape,region.XMax-region.XMin,region.YMax-region.YMin,region.ZMax-region.ZMin,region.Samples,
                    region.LocalRefinement ? " · локальное уточнение" : "");
            }
            catch (ArgumentException e) { domain.Text = e.Message + " Исправьте область в редакторе."; }
            Find<TextBlock>("PairModeNote").Text = Spatial
                ? "В каждом варианте одно семейство и одна пористость по всей форме. Зоны и переходы остаются в исходном проекте."
                : "Оба семейства заполнят одну форму. Стенка каждого подбирается под общую цель пористости.";
            PairStatus("Выберите два семейства и нажмите «Сравнить».");
            SetPairBuildState();
            Find<ScrollViewer>("PairScroll").ScrollToTop();
            Find<ComboBox>("PairFirst").Focus();
        }

        void CloseFamilyPair()
        {
            ClearFamilyPair();
            Find<Grid>("PairPage").Visibility = Visibility.Collapsed;
            Find<Grid>(pairFromAdvisor ? "AdvisorPage" : "EditorPage").Visibility = Visibility.Visible;
            Window.AllowDrop = !pairFromAdvisor;
            Find<Button>(pairFromAdvisor ? "AdvisorPairOpen" : "EditorPairOpen").Focus();
        }

        void PairInputsEdited()
        {
            if (changingPairInputs || !Find<Grid>("PairPage").IsVisible) return;
            ClearFamilyPair();
            PairStatus("Параметры изменены. Нажмите «Сравнить», чтобы построить оба варианта.");
        }

        void ClearFamilyPair()
        {
            if (pairBuildWork != null) pairBuildWork.Cancel();
            ClosePairBodies();
            pairResult = null;
            Find<TextBlock>("PairSelectionNote").Visibility = Visibility.Collapsed;
            BindPairPores(null);
            if (pairPreviews != null)
                foreach (var view in pairPreviews) view.ShowMesh(null);
            Find<StackPanel>("PairResults").Visibility = Visibility.Collapsed;
        }

        void StopPairBuild()
        {
            if (pairBuildWork == null) return;
            pairBuildWork.Cancel();
            Find<Button>("PairCancel").IsEnabled = false;
            PairStatus("Остановка построения…");
        }

        void PairStatus(string text) { Find<TextBlock>("PairStatus").Text = text; }

        void SetPairBuildState()
        {
            bool busy = pairBuildWork != null;
            foreach (string name in new[]{"PairFirst","PairSecond","PairPeriod","PairTarget","PairSingleBody"})
                Find<Control>(name).IsEnabled = !busy;
            Find<Button>("PairBuild").Visibility = Visible(!busy);
            Find<Button>("PairCancel").Visibility = Visible(busy);
            Find<Button>("PairCancel").IsEnabled = busy && !pairBuildWork.IsCancellationRequested;
        }

        void HandlePairKey(KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                var focused = Keyboard.FocusedElement as ComboBox;
                if (focused != null && focused.IsDropDownOpen) focused.IsDropDownOpen = false;
                else if (pairBuildWork != null) StopPairBuild();
                else if (pairBodySide >= 0) ClosePairBodies();
                else if (Find<Button>("PairPoreCancel").IsVisible)
                    Find<Button>("PairPoreCancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                else CloseFamilyPair();
                e.Handled = true;
            }
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && pairBuildWork == null)
            {
                Find<Button>("PairBuild").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                e.Handled = true;
            }
        }

        async Task BuildFamilyPair()
        {
            if (pairBuildWork != null || !Find<Grid>("PairPage").IsVisible) return;
            if (job != null) { PairStatus("В редакторе идёт построение. После него нажмите «Сравнить»."); return; }
            ClearFamilyPair();
            var host = stlMode ? plate : null;
            Spec spec;
            double target;
            try
            {
                spec = ReadRegion(false);
                spec.Period = ReadNumber(Find<TextBox>("PairPeriod"),"Период");
                spec.Thickness = Geometry.MinimumWallMm;
                Geometry.Validate(spec);
                target = ReadNumber(Find<TextBox>("PairTarget"),"Пористость");
                Porosity.ValidateTarget(target);
            }
            catch (ArgumentException e) { PairStatus(e.Message); return; }
            var first = (SurfaceKind)Find<ComboBox>("PairFirst").SelectedValue;
            var second = (SurfaceKind)Find<ComboBox>("PairSecond").SelectedValue;
            bool singleBody = Find<CheckBox>("PairSingleBody").IsChecked == true;
            var request = new CancellationTokenSource();
            pairBuildWork = request;
            SetPairBuildState();
            PairStatus("Построение двух вариантов…");
            try
            {
                var scenes = new Preview.Scene[2];
                Action<SurfaceKind> progress = k => Window.Dispatcher.BeginInvoke(new Action(() => {
                    if (!closed && pairBuildWork == request && !request.IsCancellationRequested)
                        PairStatus(String.Format(Ru,"Строится {0} · {1} из 2…",Catalog.Name(k),k == first ? 1 : 2));
                }));
                var pair = await Task.Run(() => {
                    var built = FamilyComparison.Build(spec,host,first,second,target,request.Token,progress,singleBody);
                    scenes[0] = Preview.PrepareMesh(built.First.Mesh,spec,null,request.Token);
                    scenes[1] = Preview.PrepareMesh(built.Second.Mesh,spec,null,request.Token);
                    return built;
                },request.Token);
                request.Token.ThrowIfCancellationRequested();
                if (closed || !Find<Grid>("PairPage").IsVisible) return;
                if (pairPreviews == null)
                {
                    pairPreviews = new[] {new Preview(), new Preview()};
                    Find<ContentControl>("PairViewA").Content = pairPreviews[0];
                    Find<ContentControl>("PairViewB").Content = pairPreviews[1];
                    pairPreviews[0].ViewChanged += delegate { MatchPairView(0); };
                    pairPreviews[1].ViewChanged += delegate { MatchPairView(1); };
                }
                ShowPairSample(pair.First,scenes[0],0);
                ShowPairSample(pair.Second,scenes[1],1);
                pairResult = pair;
                Find<StackPanel>("PairResults").Visibility = Visibility.Visible;
                BindPairPores(pair);
                PairStatus("Оба варианта готовы. Вращение и масштаб связаны в двух видах.");
            }
            catch (OperationCanceledException)
            {
                if (!closed && Find<Grid>("PairPage").IsVisible) PairStatus("Сравнение отменено. Можно начать снова.");
            }
            catch (Exception e) { if (!closed) { ClearFamilyPair(); PairStatus(e.Message); } }
            finally
            {
                pairBuildWork = null;
                if (!closed) SetPairBuildState();
                request.Dispose();
            }
        }

        void ShowPairSample(FamilyComparisonSample sample, Preview.Scene scene, int index)
        {
            SetPairMetrics(sample,index);
            pairPreviews[index].ShowMesh(scene);
            pairPreviews[index].SetBoundsVisible(false);
            pairPreviews[index].ResetView();
        }

        void SetPairMetrics(FamilyComparisonSample sample, int index)
        {
            string suffix = index == 0 ? "A" : "B";
            Find<TextBlock>("PairName"+suffix).Text = Catalog.Name(sample.Kind);
            var values = new[] {
                new KeyValuePair<string,string>("Материал, мм³",sample.MaterialMm3 < .001 ? BodyNumber(sample.MaterialMm3) : sample.MaterialMm3.ToString("N4",Ru)),
                new KeyValuePair<string,string>("Фактическая пористость, %",sample.PorosityPercent.ToString(
                    sample.PorosityPercent > 99.9999 && sample.PorosityPercent < 100 ? "0.##########" : "N4",Ru)),
                new KeyValuePair<string,string>("Связных тел",sample.BodyCount.ToString(Ru)),
                new KeyValuePair<string,string>("Номинальная стенка, мм",sample.ThicknessMm.ToString("0.#####",Ru))
            };
            Find<ItemsControl>("PairMetrics"+suffix).ItemsSource = values;
            ShowSingleBodySummary(Find<TextBlock>("PairFit"+suffix),sample.SingleBody,sample.PorosityPercent,sample.ThicknessMm);
            var kept = Find<TextBlock>("PairKept"+suffix);
            if (sample.BodyCount == sample.Bodies.Count) kept.Text = "";
            else
            {
                double remaining = sample.Bodies.Where(b => sample.IsBodyKept(b.Id)).Sum(b => b.SharePercent);
                kept.Text = String.Format(Ru,"Осталось {0} из {1} · {2} % исходного материала",sample.BodyCount,
                    sample.Bodies.Count, BodyShare(remaining, "0.##"));
            }
        }

        void MatchPairView(int source)
        {
            if (matchingPairViews || pairResult == null) return;
            matchingPairViews = true;
            try { pairPreviews[1-source].MatchView(pairPreviews[source]); }
            finally { matchingPairViews = false; }
        }
    }
}
