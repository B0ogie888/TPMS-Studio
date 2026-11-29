using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        Func<CancellationToken,string> compareHigh;
        CancellationTokenSource comparisonWork;

        static PorosityResult BuildModel(Spec spec, Plate host, double? target, GradedProfile zones, MorphProfile morph,
                                         DepthProfile depth, bool singleBody, CancellationToken token, out MorphResult transition,
                                         out DepthResult depthResult)
        {
            transition = null;
            depthResult = null;
            if (depth != null)
            {
                depthResult = DepthStructures.Build(spec, host, depth, token);
                return new PorosityResult(depthResult.Mesh, double.NaN, depthResult.MaterialCm3, depthResult.Percent);
            }
            if (morph != null)
            {
                transition = MorphStructures.Build(spec, host, morph, token);
                var report = new GradedReport {
                    ThicknessMm = transition.ThicknessMm, PlateauPercent = transition.PlateauPercent,
                    PlateauVolumeMm3 = transition.PlateauVolumeMm3, PlateauMaterialMm3 = transition.PlateauMaterialMm3,
                    ProfilePositionMm = transition.ProfilePositionMm, ProfilePercent = transition.ProfilePercent
                };
                return new PorosityResult(transition.Mesh, double.NaN, transition.MaterialCm3, transition.Percent, report);
            }
            if (singleBody) return Porosity.BuildSingleBody(spec, host, target.Value, token);
            return zones == null ? Porosity.Build(spec, host, target, token) : GradedStructures.Build(spec, host, zones, token);
        }

        void SetupRefinementComparison()
        {
            Find<Button>("CompareHigh").Click += async delegate { await CompareHighAsync(); };
        }

        void ClearRefinementComparison()
        {
            var pending = comparisonWork;
            comparisonWork = null;
            if (pending != null) pending.Cancel();
            compareHigh = null;
            Find<StackPanel>("RefinementComparisonPanel").Visibility = Visibility.Collapsed;
        }

        void SetRefinementComparison(Spec spec, Plate host, double? target, GradedProfile zones, MorphProfile morph,
                                     DepthProfile depth, PorosityResult current, MorphResult localTransition)
        {
            if (!spec.LocalRefinement) return;
            var uniform = spec.WithThickness(spec.Thickness);
            uniform.Samples = 24;
            uniform.LocalRefinement = false;
            compareHigh = token =>
            {
                DepthResult unused;
                MorphResult highTransition;
                var high = BuildModel(uniform, host, target, zones, morph, depth, current.SingleBody != null, token,
                                      out highTransition, out unused);
                int localBodies = BodyCount(current.Mesh, localTransition, token);
                int highBodies = BodyCount(high.Mesh, highTransition, token);
                double localVolume = current.MaterialCm3 * 1000, highVolume = high.MaterialCm3 * 1000;
                string text = String.Format(Ru, "Локальная: {0:N4} мм³ · тел {1}\nВысокая: {2:N4} мм³ · тел {3}\nРазница объёмов: {4:+0.####;-0.####;0} мм³.",
                    localVolume, localBodies, highVolume, highBodies, localVolume - highVolume);
                if (morph != null && morph.BridgeBand)
                    text += String.Format(Ru, "\nТел в полосе после двух срезов: {0} / {1}.",
                                          localTransition.BandBodiesAfter, highTransition.BandBodiesAfter);
                return text;
            };
            Find<Button>("CompareHigh").IsEnabled = true;
            Find<Button>("CompareHigh").Content = "Сравнить с высокой";
            Find<TextBlock>("RefinementDifference").Text = "";
            Find<StackPanel>("RefinementComparisonPanel").Visibility = Visibility.Visible;
        }

        static int BodyCount(MeshData mesh, MorphResult transition, CancellationToken token)
        {
            if (transition != null) return transition.MaterialBodiesAfter;
            return MorphBodies.Analyze(mesh, GradingAxis.Z, 0, 0, false, token).Before;
        }

        async Task CompareHighAsync()
        {
            if (comparisonWork != null) { comparisonWork.Cancel(); return; }
            if (compareHigh == null || job != null || stale) return;
            var evaluate = compareHigh;
            var request = new CancellationTokenSource();
            var button = Find<Button>("CompareHigh");
            var label = Find<TextBlock>("RefinementDifference");
            comparisonWork = request;
            button.Content = "Отменить сравнение";
            label.Text = "Строится равномерная сетка высокой детализации…";
            try
            {
                string report = await Task.Run(() => evaluate(request.Token), request.Token);
                if (comparisonWork != request || closed) return;
                request.Token.ThrowIfCancellationRequested();
                label.Text = report;
                button.IsEnabled = false;
            }
            catch (OperationCanceledException)
            {
                if (comparisonWork == request && !closed) label.Text = "Сравнение отменено.";
            }
            catch (Exception e)
            {
                if (comparisonWork == request && !closed) label.Text = "Высокая детализация: " + e.Message;
            }
            finally
            {
                if (comparisonWork == request)
                {
                    comparisonWork = null;
                    if (!closed) button.Content = "Сравнить с высокой";
                }
                request.Dispose();
            }
        }
    }
}
