using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        MorphClearanceResult pathResult, pathWitness, pathGridResult;
        CancellationTokenSource pathWork;
        GradingAxis pathAxis;
        double pathFromMm, pathToMm, pathInitialStepMm;
        double pathUpperMm=double.PositiveInfinity, pathExcludedMm=double.PositiveInfinity;
        double unresolvedDiameter=double.NaN;
        bool inspectingPath;
        string pathMessage;

        void SetupPathInspector()
        {
            Find<Button>("PathOpen").Click += delegate { OpenPathInspector(); };
            Find<Button>("PathClose").Click += delegate { ClosePathInspector(); };
            Find<Button>("PathRun").Click += async delegate { await AnalyzePath(false); };
            Find<Button>("PathRefine").Click += async delegate { await AnalyzePath(true); };
            Find<Button>("PathFile").Click += async delegate { await SelectPathFile(); };
            Find<Button>("PathCancel").Click += delegate {
                CancelPathWork();
                pathMessage="Расчёт отменён.";
                UpdatePathPanel();
            };
            Find<TextBox>("PathDiameter").TextChanged += delegate {
                if (!inspectingPath) return;
                CancelPathWork();
                pathMessage=null;
                UpdatePathPanel();
            };
            var show=Find<CheckBox>("PathShow");
            RoutedEventHandler visibilityChanged=delegate {
                if (!inspectingPath) return;
                UpdatePathView();
                UpdatePathPanel();
            };
            show.Checked += visibilityChanged;
            show.Unchecked += visibilityChanged;
            Find<Button>("PathFocus").Click += delegate { preview.FramePath(true); };
            Find<Button>("PathOverview").Click += delegate { preview.FramePath(false); };
        }

        void SetPathModel(Spec spec,MorphProfile morph)
        {
            pathAxis=morph.Axis;
            pathInitialStepMm=spec.Period/80;
            MorphClearance.PlateauPlanes(spec,morph,out pathFromMm,out pathToMm);
            Find<Button>("PathOpen").Visibility=Visibility.Visible;
        }

        void OpenPathInspector()
        {
            if (inspectingPath || mesh==null || stale || job!=null || pathInitialStepMm<=0) return;
            ClosePoreInspector();
            CloseRemovedInspector();
            inspectingPath=true;
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Collapsed;
            Find<ScrollViewer>("PathInspector").Visibility=Visibility.Visible;
            Find<Border>("GradeReportPanel").Visibility=Visibility.Collapsed;
            Find<TextBlock>("PathPlanes").Text=String.Format(Ru,"Сечения для центра шара по {0}: {1:G6} и {2:G6} мм.",pathAxis,pathFromMm,pathToMm);
            preview.BeginPathView();
            UpdatePathPanel();
            UpdatePathView();
            Find<TextBox>("PathDiameter").Focus();
        }

        void ClosePathInspector()
        {
            if (!inspectingPath) return;
            CancelPathWork();
            inspectingPath=false;
            preview.EndPathView();
            Find<ScrollViewer>("PathInspector").Visibility=Visibility.Collapsed;
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Visible;
            Find<Border>("GradeReportPanel").Visibility=Visibility.Visible;
            Find<Button>("PathOpen").Focus();
        }

        void CancelPathWork()
        {
            var request=pathWork;
            pathWork=null;
            if (request!=null) { request.Cancel(); pathMessage="Расчёт отменён."; }
        }

        void ClearPathDiagnostics()
        {
            ClosePathInspector();
            pathResult=pathWitness=pathGridResult=null;
            pathUpperMm=pathExcludedMm=double.PositiveInfinity;
            unresolvedDiameter=double.NaN;
            pathInitialStepMm=0;
            pathMessage=null;
            Find<Button>("PathOpen").Visibility=Visibility.Collapsed;
        }

        async Task AnalyzePath(bool refine)
        {
            double diameter;
            if (!inspectingPath || pathWork!=null || stale || mesh==null ||
                !TryValue(Find<TextBox>("PathDiameter"),out diameter) || diameter<=0) return;
            var model=mesh;
            var axis=pathAxis;
            double from=pathFromMm, to=pathToMm;
            if (refine && !CanRefinePath) return;
            if (!refine && PathStatus(diameter)!=ClearanceStatus.Uncertain)
            {
                pathMessage="Ответ подтверждён предыдущим расчётом этой модели.";
                UpdatePathPanel();
                return;
            }
            if (!refine && unresolvedDiameter==diameter) { UpdatePathPanel(); return; }
            bool needsGrid=refine || pathResult==null;
            string target=diameter.ToString("R",Ru);
            string checkPhase="Ищем путь или преграду для диаметра "+target+" мм…";
            string firstPhase=needsGrid ? (refine ? "Уточняем границы на более мелкой сетке…" : "Вычисляем исходные границы диаметра по модели…") : checkPhase;
            await RunPathAnalysis(firstPhase,async token => {
                if (needsGrid)
                {
                    double step=refine ? pathGridResult.StepMm/2 : pathInitialStepMm;
                    var grid=await Task.Run(() => MorphClearance.Analyze(model,axis,from,to,step,token),token);
                    token.ThrowIfCancellationRequested();
                    AcceptPathProof(grid,false);
                    pathGridResult=grid;
                }
                if (refine || PathStatus(diameter)!=ClearanceStatus.Uncertain) return;

                // Keep the strongest witness, even when it came from a different grid resolution.
                var previous=pathResult.Copy();
                previous.TakeWitness(pathWitness);
                previous.UpperDiameterMm=pathUpperMm;
                previous.ExcludedDiameterMm=pathExcludedMm;
                pathMessage=checkPhase;
                UpdatePathPanel();
                var proof=await Task.Run(() => MorphClearance.CheckDiameter(model,axis,from,to,diameter,previous,token),token);
                token.ThrowIfCancellationRequested();
                AcceptPathProof(proof,false);
                if (PathStatus(diameter)==ClearanceStatus.Uncertain) unresolvedDiameter=diameter;
            });
        }

        ClearanceStatus PathStatus(double diameter)
        {
            if (pathWitness!=null && diameter<=pathWitness.LowerDiameterMm) return ClearanceStatus.Pass;
            if (diameter>=pathExcludedMm || diameter>pathUpperMm) return ClearanceStatus.Fail;
            return ClearanceStatus.Uncertain;
        }

        void AcceptPathProof(MorphClearanceResult result,bool fromFile)
        {
            double upper=fromFile ? pathUpperMm : Math.Min(pathUpperMm,result.UpperDiameterMm);
            double excluded=fromFile ? pathExcludedMm : Math.Min(pathExcludedMm,result.ExcludedDiameterMm);
            bool improves=pathWitness==null || result.LowerDiameterMm>pathWitness.LowerDiameterMm;
            var best=improves ? result : pathWitness;
            if (best.LowerDiameterMm>upper || (best.LowerDiameterMm>0 && best.LowerDiameterMm>=excluded))
                throw new InvalidOperationException("Полученные границы диаметра противоречат подтверждённому пути.");
            if (!fromFile) pathResult=result;
            pathUpperMm=upper; pathExcludedMm=excluded;
            pathWitness=best;
            unresolvedDiameter=double.NaN;
            pathMessage=null;
            if (fromFile)
            {
                pathMessage=improves ? "Путь из CSV проверен и показан на модели." :
                    "Для пути из CSV подтверждено "+FormatPathBound(result.LowerDiameterMm,true)+" мм. Показан ранее найденный путь.";
                SetStatus("Путь из CSV проверен по модели  ·  Отрезков: "+(result.Path.Length-1).ToString(Ru));
            }
            UpdatePathView();
        }

        async Task RunPathAnalysis(string phase,Func<CancellationToken,Task> work)
        {
            var request=new CancellationTokenSource();
            pathWork=request;
            pathMessage=phase;
            UpdatePathPanel();
            try
            {
                await work(request.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (request==pathWork && !closed) pathMessage="Расчёт не завершён. "+error.Message;
            }
            finally
            {
                if (request==pathWork)
                {
                    pathWork=null;
                    if (!closed) UpdatePathPanel();
                }
                request.Dispose();
            }
        }

        bool HavePath { get { return pathWitness!=null && pathWitness.Path!=null && pathWitness.Path.Length>=2; } }
        bool CanRefinePath { get { return pathGridResult!=null && !pathGridResult.BudgetLimited && pathGridResult.StepMm>0 &&
            pathUpperMm>pathWitness.LowerDiameterMm; } }

        void UpdatePathView()
        {
            if (!inspectingPath) return;
            bool show=HavePath && Find<CheckBox>("PathShow").IsChecked==true;
            preview.DisplayPath(show ? pathWitness : null);
            Find<Button>("PathFocus").IsEnabled=Find<Button>("PathOverview").IsEnabled=show;
        }

        // Round displayed certificates outwards so a printed lower bound still fits.
        static string FormatPathBound(double value,bool lower)
        {
            if (value<=0) return "0";
            double unit=Math.Pow(10,Math.Floor(Math.Log10(value))-3);
            double rounded=(lower ? Math.Floor(value/unit) : Math.Ceiling(value/unit))*unit;
            return rounded.ToString("G4",Ru);
        }

        void UpdatePathPanel()
        {
            var verdict=Find<TextBlock>("PathVerdict");
            double diameter;
            bool valid=TryValue(Find<TextBox>("PathDiameter"),out diameter) && diameter>0;
            bool busy=pathWork!=null;
            bool uncertain=false;
            var classification=valid ? PathStatus(diameter) : ClearanceStatus.Uncertain;
            string text, color="#304C49", bounds="";
            if (!valid) { text="Введите диаметр больше нуля"; color="#9B471D"; }
            else if (pathResult==null) text=busy ? "Ищем путь в материале…" : "Готово к проверке";
            else if (classification==ClearanceStatus.Pass) { text="Диаметр проходит"; color="#12604D"; }
            else if (classification==ClearanceStatus.Fail) { text="Диаметр слишком велик"; color="#983E29"; }
            else if (busy) text="Проверка выполняется…";
            else { text="Недостаточно точности"; color="#805315"; uncertain=true; }
            if (pathResult!=null)
            {
                bounds=pathWitness.LowerDiameterMm>0 ? "Проходит как минимум "+FormatPathBound(pathWitness.LowerDiameterMm,true)+" мм."
                    : "Путь положительного диаметра пока не подтверждён.";
                if (!double.IsPositiveInfinity(pathExcludedMm) && pathExcludedMm<=pathUpperMm)
                    bounds+="\nНе проходит начиная с "+pathExcludedMm.ToString("R",Ru)+" мм.";
                else if (pathUpperMm==0) bounds="Шар положительного диаметра пройти не может.";
                else if (!double.IsPositiveInfinity(pathUpperMm)) bounds+="\nВерхняя граница возможного: "+FormatPathBound(pathUpperMm,false)+" мм.";
            }
            verdict.Text=text;
            verdict.Foreground=(Brush)new BrushConverter().ConvertFromString(color);
            var boundText=Find<TextBlock>("PathBounds");
            boundText.Text=bounds; boundText.Visibility=Visible(bounds.Length>0);
            string progress=pathMessage;
            if (busy)
            {
                if (String.IsNullOrEmpty(progress)) progress=pathResult==null ? "Анализируем итоговую сетку модели…" : "Уточняем границы. Предыдущий результат доступен.";
            }
            else if (pathResult!=null)
            {
                string quality=pathResult.StepMm>0 ? "Шаг последнего расчёта "+pathResult.StepMm.ToString("G4",Ru)+" мм."
                    : "У сечений нет общего тела, через которое мог бы пройти шар.";
                if (pathResult.UpperStepMm>0 && pathResult.UpperStepMm<pathResult.StepMm*(1-1e-8))
                    quality=String.Format(Ru,"Общий шаг {0:G4} мм. Наименьший локальный шаг уточнения верхнего предела — {1:G4} мм.",
                        pathResult.StepMm,pathResult.UpperStepMm);
                if (uncertain && unresolvedDiameter==diameter) quality+=" Доступного вычислительного бюджета не хватило для проверки этого диаметра.";
                else if (uncertain) quality+=" Нажмите «Проверить» для поиска пути или преграды при этом диаметре.";
                else if (pathResult.BudgetLimited && pathUpperMm>pathWitness.LowerDiameterMm) quality+=" Достигнут предел вычислительного бюджета этого расчёта.";
                progress=String.IsNullOrEmpty(progress) ? quality : progress+" "+quality;
            }
            var progressText=Find<TextBlock>("PathProgress");
            progressText.Text=progress; progressText.Visibility=Visible(!String.IsNullOrEmpty(progress));
            Find<Button>("PathRun").IsEnabled=valid && !busy;
            Find<Button>("PathFile").Visibility=Visible(pathResult!=null);
            Find<Button>("PathFile").IsEnabled=!busy;
            Find<Button>("PathCancel").Visibility=Visible(busy);
            Find<Button>("PathRefine").Visibility=Visible(CanRefinePath);
            Find<Button>("PathRefine").IsEnabled=valid && !busy;
            Find<StackPanel>("PathViewTools").Visibility=Visible(HavePath);
            if (HavePath)
            {
                var p=pathWitness.Bottleneck;
                string details=String.Format(Ru,"Узкое место пути, мм\nX {0:G5}   Y {1:G5}   Z {2:G5}\nРасстояние до стенки: {3:G4} мм.",p.X,p.Y,p.Z,pathWitness.PathDiameterMm/2);
                if (classification==ClearanceStatus.Fail && Find<CheckBox>("PathShow").IsChecked==true)
                    details="В 3D показан подтверждённый путь для меньшего шара Ø "+FormatPathBound(pathWitness.LowerDiameterMm,true)+" мм.\n"+details;
                Find<TextBlock>("PathDetails").Text=details;
            }
        }
    }
}
