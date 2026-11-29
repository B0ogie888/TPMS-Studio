using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        Spec pairPoreSpec;
        FamilyComparisonResult pairPoreModels;
        FamilyPoreComparison pairPoreProof;
        CancellationTokenSource pairPoreWork;
        readonly ComboBox[] pairPoreAxes = new ComboBox[2];
        readonly TextBox[] pairPorePositions = new TextBox[2];
        PorePort[] markedPairPorts;
        bool loadingPairPorts;

        void SetupPairPores()
        {
            for (int i = 0; i < 2; i++)
            {
                string name = i == 0 ? "PairPoreIn" : "PairPoreOut";
                pairPoreAxes[i] = Find<ComboBox>(name + "Axis");
                pairPoreAxes[i].ItemsSource = Enum.GetValues(typeof(GradingAxis));
                pairPorePositions[i] = Find<TextBox>(name + "Position");
                int index = i;
                pairPoreAxes[i].SelectionChanged += delegate {
                    if (loadingPairPorts || pairPoreModels == null) return;
                    pairPorePositions[index].Text = DefaultPairCut(index).ToString("G12", Ru);
                    ChangePairPoreInput(true);
                };
                pairPorePositions[i].TextChanged += delegate { ChangePairPoreInput(true); };
            }
            var fromEditor = Find<CheckBox>("PairPoreFromEditor");
            fromEditor.Checked += delegate { CopyMarkedPairPorts(true); };
            fromEditor.Unchecked += delegate { CopyMarkedPairPorts(false); };
            Find<TextBox>("PairPoreDiameter").TextChanged += delegate { ChangePairPoreInput(false); };
            Find<Button>("PairPoreRun").Click += async delegate { await RunPairPores(); };
            Find<Button>("PairPoreCancel").Click += delegate {
                CancelPairPoreCheck(); ChangePairPoreInput(false);
                Find<TextBlock>("PairPoreHint").Text = "Проверка отменена. Можно изменить диаметр или повторить расчёт.";
            };
            Find<Expander>("PairPorePanel").Expanded += delegate {
                if (pairPoreModels == null) return;
                if (pairBodySide >= 0) ClosePairBodies();
                string hint;
                double diameter;
                var ports = ReadPairPorts(out hint);
                ShowPairPoreProof(ports,TryValue(Find<TextBox>("PairPoreDiameter"),out diameter) ? diameter : 0);
            };
            Find<Expander>("PairPorePanel").Collapsed += delegate { HidePairPoreOverlays(); };
        }

        double DefaultPairCut(int index)
        {
            var axis = (GradingAxis)pairPoreAxes[index].SelectedItem;
            double lo, hi;
            PairPoreRange(axis,out lo,out hi);
            return lo + (hi-lo) * (index == 0 ? .25 : .75);
        }

        void PairPoreRange(GradingAxis axis,out double lo,out double hi)
        {
            lo = axis == GradingAxis.X ? pairPoreSpec.XMin : axis == GradingAxis.Y ? pairPoreSpec.YMin : pairPoreSpec.ZMin;
            hi = axis == GradingAxis.X ? pairPoreSpec.XMax : axis == GradingAxis.Y ? pairPoreSpec.YMax : pairPoreSpec.ZMax;
        }

        void BindPairPores(FamilyComparisonResult models)
        {
            CancelPairPoreCheck();
            if (pairPoreModels != null) HidePairPoreOverlays();
            pairPoreModels = models;
            pairPoreSpec = models == null ? null : models.DomainSpec;
            pairPoreProof = null;
            markedPairPorts = null;
            var panel = Find<Expander>("PairPorePanel");
            panel.Visibility = Visible(models != null);
            if (models == null) return;

            var spec = pairPoreSpec;
            bool same = porePorts != null && poreSpec != null && poreHost == models.DomainHost &&
                spec.XMin == poreSpec.XMin && spec.YMin == poreSpec.YMin && spec.ZMin == poreSpec.ZMin &&
                spec.XMax == poreSpec.XMax && spec.YMax == poreSpec.YMax && spec.ZMax == poreSpec.ZMax;
            if (same && Array.TrueForAll(porePorts, p => p.Selected && p.Valid))
                markedPairPorts = Array.ConvertAll(porePorts, p => p.ToPort());
            loadingPairPorts = true;
            try
            {
                var fromEditor = Find<CheckBox>("PairPoreFromEditor");
                fromEditor.IsChecked = markedPairPorts != null;
                fromEditor.Visibility = Visible(markedPairPorts != null);
                for (int i = 0; i < 2; i++)
                {
                    var port = markedPairPorts == null ? null : markedPairPorts[i];
                    bool transition = same && poreMorph != null;
                    pairPoreAxes[i].SelectedItem = port != null ? port.Axis : transition ? poreMorph.Axis : GradingAxis.Z;
                    double position = port != null ? port.PositionMm : transition
                        ? poreMorph.Center + poreMorph.Width * (i == 0 ? -.5 : .5) : DefaultPairCut(i);
                    pairPorePositions[i].Text = position.ToString("R",Ru);
                    pairPoreAxes[i].IsEnabled = pairPorePositions[i].IsEnabled = port == null;
                }
            }
            finally { loadingPairPorts = false; }
            ChangePairPoreInput(true);
        }

        void CopyMarkedPairPorts(bool use)
        {
            if (loadingPairPorts || pairPoreModels == null) return;
            loadingPairPorts = true;
            try
            {
                for (int i = 0; i < 2; i++)
                {
                    pairPoreAxes[i].IsEnabled = pairPorePositions[i].IsEnabled = !use;
                    if (!use || markedPairPorts == null) continue;
                    pairPoreAxes[i].SelectedItem = markedPairPorts[i].Axis;
                    pairPorePositions[i].Text = markedPairPorts[i].PositionMm.ToString("R",Ru);
                }
            }
            finally { loadingPairPorts = false; }
            ChangePairPoreInput(true);
        }

        PorePort[] ReadPairPorts(out string hint)
        {
            var ports = new PorePort[2];
            bool useMarked = markedPairPorts != null && Find<CheckBox>("PairPoreFromEditor").IsChecked == true;
            for (int i = 0; i < ports.Length; i++)
            {
                var axis = (GradingAxis)pairPoreAxes[i].SelectedItem;
                double lo, hi, position;
                PairPoreRange(axis,out lo,out hi);
                if (!TryValue(pairPorePositions[i],out position) || !(position > lo && position < hi))
                {
                    hint = String.Format(Ru,"Введите координату {0} строго между {1:G6} и {2:G6} мм.",
                        i == 0 ? "входа" : "выхода",lo,hi);
                    return null;
                }
                ports[i] = useMarked ? markedPairPorts[i] : new PorePort(axis,position);
            }
            if (ports[0].OverlapsOnSamePlane(ports[1]))
            {
                hint = "Вход и выход совпадают. Выберите разные срезы или раздельные круги на одном срезе.";
                return null;
            }
            hint = useMarked ? "Вход и выход взяты из редактора. " +
                DescribePort(PairPoreSlice(ports[0])) + " → " + DescribePort(PairPoreSlice(ports[1])) : "Проверяются все открытые поры каждого среза.";
            return ports;
        }

        void CancelPairPoreCheck()
        {
            var pending = pairPoreWork;
            pairPoreWork = null;
            if (pending != null) pending.Cancel();
        }

        void RefreshPoresAfterBodyEdit(FamilyComparisonResult models)
        {
            // The domain and both ports stay fixed when the solid is filtered.
            pairPoreModels = models;
            ChangePairPoreInput(true);
        }

        void ChangePairPoreInput(bool portsChanged)
        {
            if (loadingPairPorts || pairPoreModels == null) return;
            CancelPairPoreCheck();
            if (portsChanged) pairPoreProof = null;
            string hint;
            var ports = ReadPairPorts(out hint);
            double diameter;
            bool valid = TryValue(Find<TextBox>("PairPoreDiameter"),out diameter) && diameter > 0;
            Find<Button>("PairPoreRun").IsEnabled = ports != null && valid;
            Find<Button>("PairPoreCancel").Visibility = Visibility.Collapsed;
            Find<TextBlock>("PairPoreHint").Text = valid ? hint : "Введите положительный диаметр шара в миллиметрах.";
            ShowPairPoreProof(ports,valid ? diameter : 0);
        }

        async Task RunPairPores()
        {
            if (pairPoreModels == null || pairPoreWork != null) return;
            string hint;
            var ports = ReadPairPorts(out hint);
            double diameter;
            if (ports == null || !TryValue(Find<TextBox>("PairPoreDiameter"),out diameter) || diameter <= 0) return;
            var models = pairPoreModels;
            var previous = pairPoreProof;
            var request = new CancellationTokenSource();
            pairPoreWork = request;
            var status = Find<TextBlock>("PairPoreHint");
            status.Text = "Ищем путь между выбранными срезами…";
            Find<Button>("PairPoreRun").IsEnabled = false;
            Find<Button>("PairPoreCancel").Visibility = Visibility.Visible;
            var progress = new Progress<SurfaceKind>(kind => {
                if (pairPoreWork == request && !closed) status.Text = "Проверяем " + Catalog.Name(kind) + "…";
            });
            try
            {
                var result = await Task.Run(() => FamilyComparisonPores.Check(models,ports[0],ports[1],
                    diameter,request.Token,previous,((IProgress<SurfaceKind>)progress).Report),request.Token);
                if (pairPoreWork != request || closed) return;
                pairPoreProof = result;
                status.Text = hint;
                ShowPairPoreProof(ports,diameter);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (pairPoreWork == request && !closed) status.Text = "Не удалось закончить расчёт. " + ex.Message;
            }
            finally
            {
                if (pairPoreWork == request)
                {
                    pairPoreWork = null;
                    if (!closed)
                    {
                        Find<Button>("PairPoreRun").IsEnabled = true;
                        Find<Button>("PairPoreCancel").Visibility = Visibility.Collapsed;
                    }
                }
                request.Dispose();
            }
        }

        void HidePairPoreOverlays()
        {
            if (pairPreviews == null) return;
            foreach (var view in pairPreviews)
            {
                if (view == null) continue;
                view.SetPorePlanes(null,null,0,false);
                view.EndPathView();
            }
        }

        static PoreSlice PairPoreSlice(PorePort port)
        {
            return new PoreSlice { Axis = port.Axis, Position = port.PositionMm, Center = port.Center,
                Radius = double.IsInfinity(port.RadiusMm) ? 0 : port.RadiusMm, Valid = true, Selected = true };
        }

        void ShowPairPoreProof(PorePort[] ports, double diameter)
        {
            bool visible = pairPoreProof != null && ports != null && diameter > 0;
            Find<Grid>("PairPoreVerdicts").Visibility = Visible(visible);
            if (ports == null || !Find<Expander>("PairPorePanel").IsExpanded)
            {
                HidePairPoreOverlays();
                return;
            }
            var slices = Array.ConvertAll(ports,PairPoreSlice);
            for (int i = 0; i < 2; i++)
            {
                var view = pairPreviews[i];
                var proof = !visible ? null : i == 0 ? pairPoreProof.First : pairPoreProof.Second;
                var sample = i == 0 ? pairPoreModels.First : pairPoreModels.Second;
                view.SetPorePlanes(pairPoreSpec,slices,0,false);
                view.BeginPathView();
                bool path = proof != null && proof.Path.Length >= 2 && proof.LowerDiameterMm > 0;
                view.DisplayPath(path ? new MorphClearanceResult { Path = proof.Path, Bottleneck = proof.Bottleneck,
                    NearestSurface = proof.NearestSurface, LowerDiameterMm = proof.LowerDiameterMm,
                    PathDiameterMm = proof.LowerDiameterMm, StepMm = proof.StepMm } : null,true);
                if (proof == null) continue;
                string key = i == 0 ? "PairPoreFirst" : "PairPoreSecond";
                var verdict = proof.Classify(diameter);
                string message = verdict == ClearanceStatus.Pass ? "проходит" : verdict == ClearanceStatus.Fail
                    ? "не проходит" : "диаметр пока не подтверждён";
                Find<TextBlock>(key).Text = String.Format(Ru,"{0} · Ø {1} мм — {2}",Catalog.Name(sample.Kind),
                    diameter.ToString("R",Ru),message);
                string lower = path ? "Проходит не меньше " + FormatPathBound(proof.LowerDiameterMm,true) + " мм."
                                    : "Подтверждённого пути пока нет.";
                string upper = double.IsPositiveInfinity(proof.UpperDiameterMm) ? " Верхняя граница пока неизвестна." :
                    " Верхняя граница — " + FormatPathBound(proof.UpperDiameterMm,false) + " мм.";
                Find<TextBlock>(key+"Bounds").Text = lower + upper;
            }
        }
    }
}
