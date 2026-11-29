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
        Spec poreSpec;
        Plate poreHost;
        MorphProfile poreMorph;
        PoreSlice[] porePorts;
        PoreRouteResult poreResult;
        CancellationTokenSource poreWork;
        int poreActive;
        bool inspectingPores, porePicking, loadingPoreEditor;
        Visibility reportBeforePores;
        string poreMessage, poreMiss, helpBeforePores;

        void SetupPoreInspector()
        {
            Find<Button>("PoreOpen").Click+=delegate { OpenPoreInspector(); };
            Find<Button>("PoreClose").Click+=delegate { ClosePoreInspector(); };
            Find<Button>("PoreIn").Click+=delegate { SelectPoreEditor(0,true); };
            Find<Button>("PoreOut").Click+=delegate { SelectPoreEditor(1,true); };
            Find<Button>("PorePreset").Click+=delegate { UseMorphPorts(); };
            Find<ComboBox>("PoreAxis").SelectionChanged+=delegate { PoreEditorChanged(true); };
            Find<TextBox>("PorePosition").TextChanged+=delegate { PoreEditorChanged(false); };
            Find<TextBox>("PoreRadius").TextChanged+=delegate { PoreEditorChanged(false); };
            Find<RadioButton>("PoreWhole").Checked+=delegate { PoreEditorChanged(false); };
            Find<RadioButton>("PoreDisk").Checked+=delegate { PoreEditorChanged(false); };
            Find<TextBox>("PoreDiameter").TextChanged+=delegate {
                if (!inspectingPores) return;
                CancelPoreCheck(); poreMessage=null; UpdatePorePanel();
            };
            Find<Button>("PoreRun").Click+=async delegate { await CheckPorePath(); };
            Find<Button>("PoreCancel").Click+=delegate {
                CancelPoreCheck(); poreMessage="Расчёт отменён."; UpdatePorePanel();
            };
            Find<Button>("PoreFocus").Click+=delegate { preview.FramePath(true); };
            Find<Button>("PoreOverview").Click+=delegate { preview.FramePath(false); };
            preview.PorePicked+=ConfirmPorePort;
            preview.PorePickMissed+=delegate(string reason) { poreMiss=reason; UpdatePorePanel(); };
            preview.PoreViewChanged+=delegate {
                if (poreMiss!=null && porePorts[poreActive].Valid) { poreMiss=null; UpdatePorePanel(); }
            };
        }

        void SetPoreModel(Spec spec,Plate host,MorphProfile morph)
        {
            poreSpec=spec; poreHost=host; poreMorph=morph;
            porePorts=InitialPorePorts();
            Find<Button>("PoreOpen").Visibility=Visibility.Visible;
        }

        PoreSlice[] InitialPorePorts()
        {
            var axis=poreMorph==null ? GradingAxis.Z : poreMorph.Axis;
            double lo,hi;
            PoreRange(axis,out lo,out hi);
            double from=poreMorph==null ? lo+(hi-lo)*.25 : poreMorph.Center-poreMorph.Width/2;
            double to=poreMorph==null ? lo+(hi-lo)*.75 : poreMorph.Center+poreMorph.Width/2;
            return new[] {new PoreSlice {Axis=axis,Position=from,Valid=true},new PoreSlice {Axis=axis,Position=to,Valid=true}};
        }

        void PoreRange(GradingAxis axis,out double lo,out double hi)
        {
            lo=axis==GradingAxis.X ? poreSpec.XMin : axis==GradingAxis.Y ? poreSpec.YMin : poreSpec.ZMin;
            hi=axis==GradingAxis.X ? poreSpec.XMax : axis==GradingAxis.Y ? poreSpec.YMax : poreSpec.ZMax;
        }

        void OpenPoreInspector()
        {
            if (inspectingPores || poreSpec==null || mesh==null || stale || job!=null) return;
            if (preview.IsPicking) StopDepthPicker();
            ClosePathInspector(); CloseRemovedInspector();
            inspectingPores=true;
            helpBeforePores=Find<TextBlock>("ViewportHelp").Text;
            reportBeforePores=Find<Border>("GradeReportPanel").Visibility;
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Collapsed;
            Find<Border>("GradeReportPanel").Visibility=Visibility.Collapsed;
            Find<ScrollViewer>("PoreInspector").Visibility=Visibility.Visible;
            Find<Button>("PoreOpen").Visibility=Visibility.Collapsed;
            Find<Button>("PorePreset").Visibility=Visible(poreMorph!=null);
            preview.SetPoreGeometry(mesh,poreHost);
            preview.BeginPathView();
            SelectPoreEditor(!porePorts[0].Selected ? 0 : 1,!porePorts[0].Selected || !porePorts[1].Selected);
            ShowPorePath();
            Find<Button>("PoreIn").Focus();
        }

        void ClosePoreInspector()
        {
            if (!inspectingPores) return;
            CancelPoreCheck();
            inspectingPores=false;
            preview.SetPorePlanes(null,null,0,false);
            preview.SetPoreGeometry(null,null);
            preview.EndPathView();
            Find<TextBlock>("ViewportHelp").Text=helpBeforePores;
            Find<ScrollViewer>("PoreInspector").Visibility=Visibility.Collapsed;
            Find<ScrollViewer>("ParameterScroll").Visibility=Visibility.Visible;
            Find<Border>("GradeReportPanel").Visibility=reportBeforePores;
            Find<Button>("PoreOpen").Visibility=Visibility.Visible;
            Find<Button>("PoreOpen").Focus();
        }

        void ClearPoreModel()
        {
            ClosePoreInspector();
            poreSpec=null; poreHost=null; poreMorph=null; porePorts=null;
            poreResult=null; poreMessage=null; poreMiss=null;
            Find<Button>("PoreOpen").Visibility=Visibility.Collapsed;
        }

        void SelectPoreEditor(int id,bool picking)
        {
            poreActive=id; porePicking=picking; poreMiss=null;
            var s=porePorts[id];
            // Reopening a port restores its last usable numeric coordinates.
            s.Valid=true;
            loadingPoreEditor=true;
            try
            {
                Find<ComboBox>("PoreAxis").SelectedIndex=(int)s.Axis;
                Find<TextBox>("PorePosition").Text=s.Position.ToString("R",Ru);
                Find<RadioButton>(s.Radius>0 ? "PoreDisk" : "PoreWhole").IsChecked=true;
                Find<TextBox>("PoreRadius").Text=s.Radius>0 ? s.Radius.ToString("R",Ru) : "1,5";
            }
            finally { loadingPoreEditor=false; }
            UpdatePorePanel();
        }

        void PoreEditorChanged(bool axisChanged)
        {
            if (loadingPoreEditor || !inspectingPores) return;
            var s=porePorts[poreActive];
            s.Axis=(GradingAxis)Find<ComboBox>("PoreAxis").SelectedIndex;
            double lo,hi;
            PoreRange(s.Axis,out lo,out hi);
            if (axisChanged)
            {
                loadingPoreEditor=true;
                try { Find<TextBox>("PorePosition").Text=(lo+(hi-lo)*(poreActive==0 ? .25 : .75)).ToString("G12",Ru); }
                finally { loadingPoreEditor=false; }
            }
            double position,radius;
            bool validPosition=TryValue(Find<TextBox>("PorePosition"),out position) && position>lo && position<hi;
            bool local=Find<RadioButton>("PoreDisk").IsChecked==true;
            bool validRadius=TryValue(Find<TextBox>("PoreRadius"),out radius) && radius>0;
            s.Valid=validPosition && (!local || validRadius);
            if (!local) s.Radius=0;
            else if (validRadius) s.Radius=radius;
            else if (s.Radius<=0) s.Radius=1.5;
            if (validPosition) s.Position=position;
            s.Selected=false;
            porePicking=true;
            poreMiss=!validPosition ? String.Format(Ru,"Введите координату строго между {0:G6} и {1:G6} мм.",lo,hi) :
                     local && !validRadius ? "Введите радиус области больше нуля." : null;
            ForgetPorePath();
            UpdatePorePanel();
        }

        void ConfirmPorePort(V3 point)
        {
            if (!inspectingPores || !porePicking) return;
            var s=porePorts[poreActive];
            if (!s.Valid) return;
            bool changed=!s.Selected || (s.Radius>0 && (s.Center.X!=point.X || s.Center.Y!=point.Y || s.Center.Z!=point.Z));
            if (changed) ForgetPorePath();
            s.Selected=true; s.Center=point;
            int other=1-poreActive;
            SelectPoreEditor(porePorts[other].Selected ? poreActive : other,!porePorts[other].Selected);
        }

        void UseMorphPorts()
        {
            if (poreMorph==null) return;
            ForgetPorePath(); porePorts=InitialPorePorts();
            porePorts[0].Selected=porePorts[1].Selected=true;
            SelectPoreEditor(0,false);
        }

        void CancelPoreCheck()
        {
            var pending=poreWork;
            poreWork=null;
            if (pending!=null) pending.Cancel();
        }

        void ForgetPorePath()
        {
            CancelPoreCheck(); poreResult=null; poreMessage=null;
            preview.DisplayPath(null,true);
        }

        async Task CheckPorePath()
        {
            double diameter;
            if (!inspectingPores || poreWork!=null || stale || !porePorts[0].Selected || !porePorts[1].Selected ||
                !TryValue(Find<TextBox>("PoreDiameter"),out diameter) || diameter<=0) return;
            if (poreResult!=null && poreResult.Classify(diameter)!=ClearanceStatus.Uncertain) { UpdatePorePanel(); return; }
            var model=mesh;
            var spec=poreSpec;
            var host=poreHost;
            var previous=poreResult;
            var input=porePorts[0].ToPort();
            var output=porePorts[1].ToPort();
            var request=new CancellationTokenSource();
            poreWork=request; porePicking=false; poreMessage=null; poreMiss=null;
            UpdatePorePanel();
            try
            {
                var result=await Task.Run(()=>PoreRoute.CheckDiameter(model,spec,host,input,output,diameter,previous,request.Token),request.Token);
                if (poreWork!=request || stale || mesh!=model || closed) return;
                poreResult=result;
                ShowPorePath();
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { if (poreWork==request && !closed) poreMessage=e.Message; }
            finally
            {
                if (poreWork==request) { poreWork=null; if (!closed && inspectingPores) UpdatePorePanel(); }
                request.Dispose();
            }
        }

        void ShowPorePath()
        {
            if (poreResult==null || poreResult.Path.Length<2) { preview.DisplayPath(null,true); return; }
            preview.DisplayPath(new MorphClearanceResult {Path=poreResult.Path, Bottleneck=poreResult.Bottleneck,
                NearestSurface=poreResult.NearestSurface, LowerDiameterMm=poreResult.LowerDiameterMm,
                PathDiameterMm=poreResult.LowerDiameterMm, StepMm=poreResult.StepMm});
        }

        static string DescribePort(PoreSlice s)
        {
            if (!s.Selected) return "выберите срез";
            string plane=s.Axis+" = "+s.Position.ToString("G6",Ru)+" мм";
            if (s.Radius<=0) return plane+" · весь срез";
            var u=(GradingAxis)(((int)s.Axis+1)%3);
            var v=(GradingAxis)(((int)s.Axis+2)%3);
            return String.Format(Ru,"{0} · круг R {1:G4} мм ({2} {3:G4}, {4} {5:G4})",plane,s.Radius,
                u,GradedProfile.Coordinate(s.Center,u),v,GradedProfile.Coordinate(s.Center,v));
        }

        void UpdatePorePanel()
        {
            if (!inspectingPores) return;
            bool busy=poreWork!=null, local=Find<RadioButton>("PoreDisk").IsChecked==true;
            bool pair=porePorts[0].Selected && porePorts[1].Selected;
            bool overlap=pair && porePorts[0].ToPort().OverlapsOnSamePlane(porePorts[1].ToPort());
            double diameter;
            bool valid=TryValue(Find<TextBox>("PoreDiameter"),out diameter) && diameter>0;
            Find<TextBlock>("PorePorts").Text="Вход: "+DescribePort(porePorts[0])+"\nВыход: "+DescribePort(porePorts[1]);
            Find<TextBlock>("PoreEditing").Text=poreActive==0 ? "Срез входа" : "Срез выхода";
            Find<StackPanel>("PoreRadiusPanel").Visibility=Visible(local);
            string hint=poreMiss;
            if (hint==null) hint=porePicking ? (local ? "Нажмите центр круглой области на активном срезе в 3D. Центр шара пересечёт этот круг." :
                "Нажмите внутри цветной рамки в 3D. Поиск выберет открытую пору на этом срезе.") :
                "Вход отмечен зелёным, выход — оранжевым.";
            if (porePicking && poreMiss==null) hint+=" Цветом показаны открытые поры активного среза.";
            Find<TextBlock>("PorePickHint").Text=hint;
            Find<TextBlock>("ViewportHelp").Text=porePicking && !busy ? "Щелчок · выбрать на срезе     ЛКМ + движение · вращать" : helpBeforePores;
            preview.SetPorePlanes(poreSpec,porePorts,poreActive,porePicking && !busy);
            var verdict=Find<TextBlock>("PoreVerdict");
            string message,color="#304C49", bounds="";
            var classification=poreResult!=null && valid ? poreResult.Classify(diameter) : ClearanceStatus.Uncertain;
            if (!valid) { message="Введите положительный диаметр"; color="#9B471D"; }
            else if (busy) message="Ищем путь через поры…";
            else if (!pair) message="Выберите вход и выход";
            else if (overlap) { message="Области входа и выхода совпадают или пересекаются"; color="#9B471D"; }
            else if (poreResult==null) message=poreMessage==null ? "Готово к проверке" : "Расчёт не завершён";
            else if (classification==ClearanceStatus.Pass) { message="Шар проходит через поры"; color="#12604D"; }
            else if (classification==ClearanceStatus.Fail) { message="Шар этого диаметра не проходит"; color="#983E29"; }
            else { message="Диаметр пока не подтверждён"; color="#805315"; }
            if (poreResult!=null)
            {
                if (poreResult.LowerDiameterMm>0) bounds="Подтверждён проход Ø "+FormatPathBound(poreResult.LowerDiameterMm,true)+" мм.";
                if (!double.IsPositiveInfinity(poreResult.UpperDiameterMm))
                    bounds+=(bounds.Length>0 ? "\n" : "")+"Верхняя граница диаметра: "+FormatPathBound(poreResult.UpperDiameterMm,false)+" мм.";
            }
            verdict.Text=message;
            verdict.Foreground=(Brush)new BrushConverter().ConvertFromString(color);
            Find<TextBlock>("PoreBounds").Text=bounds;
            Find<TextBlock>("PoreBounds").Visibility=Visible(bounds.Length>0);
            Find<Button>("PoreRun").IsEnabled=pair && !overlap && valid && !busy;
            Find<Button>("PoreCancel").Visibility=Visible(busy);
            bool path=poreResult!=null && poreResult.Path.Length>1;
            Find<WrapPanel>("PoreViewTools").Visibility=Visible(path);
            Find<TextBlock>("PoreDetails").Text=poreMessage ?? (path ?
                ((classification==ClearanceStatus.Pass ? "" : "Показан путь для подтверждённого меньшего диаметра. ")+
                 "Голубая линия — траектория центра. Жёлтое кольцо отмечает самое тесное место найденного пути.") :
                (busy ? "Проверяем расстояние до стенок структуры и до границы исходной формы." : ""));
        }
    }
}
