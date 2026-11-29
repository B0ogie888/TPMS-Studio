using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        readonly HashSet<int> depthFaces = new HashSet<int>(), pendingDepthFit = new HashSet<int>();
        MeshData depthBoundary;
        double? depthEstimate;
        CancellationTokenSource pickWork;
        bool switchedDomainForDepth;
        string pickTitle, pickBoundsLabel;
        bool ByDepth { get { return ByGrading && Find<RadioButton>("DepthPlacement").IsChecked == true; } }

        void SetupDepth()
        {
            var pick = Find<CheckBox>("DepthPick");
            pick.Click += delegate { SyncDepthPicker(); };
            foreach (string name in new[] {"DepthAdd","DepthRemove"})
                Find<RadioButton>(name).Click += delegate {
                    if (!ByDepth || plate==null) return;
                    pick.IsChecked=true;
                    SyncDepthPicker();
                };
            Find<Button>("DepthChooseStl").Click += delegate { ChoosePlate(); };
            Find<Button>("DepthClear").Click += delegate {
                CancelPickWork();
                depthFaces.Clear(); depthEstimate = null;
                Edited(); SyncDepthPicker();
            };
            Find<ComboBox>("DepthPickSize").SelectionChanged += delegate {
                Find<TextBox>("DepthPickAngle").IsEnabled = Find<ComboBox>("DepthPickSize").SelectedIndex == 1;
            };
            preview.FacePicked += async delegate(int face) { await ApplyDepthPickAsync(face); };
        }

        void CancelPickWork() { if (pickWork != null) { pickWork.Cancel(); pickWork = null; } }

        void ResetDepthBody(DepthProfile restored)
        {
            StopDepthPicker();
            depthFaces.Clear(); pendingDepthFit.Clear(); depthBoundary = null; depthEstimate = null;
            switchedDomainForDepth = false;
            if (restored != null) depthFaces.UnionWith(restored.FaceIndices);
            Find<CheckBox>("DepthPick").IsChecked = false;
        }

        void PrepareDepthDomain()
        {
            if (ByDepth)
            {
                if (!stlMode) { switchedDomainForDepth = true; stlMode = true; Find<RadioButton>("StlMode").IsChecked = true; }
                if (depthFaces.Count == 0) Find<CheckBox>("DepthPick").IsChecked = true;
            }
            else if (switchedDomainForDepth)
            {
                switchedDomainForDepth = false;
                stlMode = false; Find<RadioButton>(planes ? "Planes" : "Dimensions").IsChecked = true;
            }
        }

        void StopDepthPicker()
        {
            bool wasPicking=preview.IsPicking;
            CancelPickWork();
            Find<CheckBox>("DepthPick").IsChecked = false;
            preview.EndPicking();
            if(wasPicking)
            {
                Find<TextBlock>("SurfaceTitle").Text=pickTitle;
                Find<CheckBox>("BoundsCheck").Content=pickBoundsLabel;
            }
            Find<TextBlock>("ViewportHelp").Text = "ЛКМ · вращение     Колесо · масштаб     ПКМ · сдвиг";
            Find<Button>("ExportButton").IsEnabled = mesh != null && !stale && job == null;
            if(wasPicking) Banner(!stale && mesh!=null ? null : mesh==null ? "Постройте модель" : "Показана предыдущая геометрия");
        }
        void SyncDepthPicker()
        {
            if (!ByDepth || plate == null || !stlMode || Find<CheckBox>("DepthPick").IsChecked != true)
            {
                StopDepthPicker(); return;
            }
            if (depthBoundary == null) depthBoundary = plate.BoundaryMesh;
            if(!preview.IsPicking)
            {
                pickTitle=Find<TextBlock>("SurfaceTitle").Text;
                pickBoundsLabel=Find<CheckBox>("BoundsCheck").Content as string;
            }
            preview.ShowPickingMesh(plate,depthBoundary,depthFaces);
            Find<TextBlock>("SurfaceTitle").Text="Исходная STL-деталь";
            Find<CheckBox>("BoundsCheck").Content="Габариты";
            Find<TextBlock>("ViewportHelp").Text = "Щелчок · выбрать грань     ЛКМ + движение · вращать";
            Find<Button>("ExportButton").IsEnabled = false;
            Banner("Выбор на исходной поверхности STL");
        }

        async Task ApplyDepthPickAsync(int face)
        {
            if (!ByDepth || !preview.IsPicking || plate == null || pickWork != null) return;
            if (face < 0) { SetStatus("Щёлкните по видимой грани исходной STL-детали."); return; }
            bool grow = Find<ComboBox>("DepthPickSize").SelectedIndex == 1;
            bool remove = Find<RadioButton>("DepthRemove").IsChecked == true;
            double angle = 0;
            if (grow && (!TryValue(Find<TextBox>("DepthPickAngle"),out angle) || angle < 0 || angle > 180))
            { SetStatus("Введите угол гладкого участка от 0 до 180 градусов."); return; }
            var body = plate;
            var boundary = depthBoundary;
            var selected = new HashSet<int>(depthFaces);
            int initialCount = selected.Count;
            var request = new CancellationTokenSource();
            var token = request.Token;
            pickWork = request;
            SetStatus("Определение участка и оценка диапазона глубины…");
            try
            {
                double? estimate = await Task.Run(delegate {
                    var patch = grow ? DepthSurface.GrowPatch(boundary,face,angle,token) : new[] {face};
                    if (remove) selected.ExceptWith(patch); else selected.UnionWith(patch);
                    if (selected.Count == initialCount) return (double?)null;
                    if (selected.Count == 0) return (double?)null;
                    var surface = DepthSurface.Create(body,selected.ToArray(),token);
                    return (double?)EstimateDepth(body,boundary,surface,token);
                }, token);
                if (closed || request != pickWork || !ByDepth || body != plate) return;
                if (selected.Count == initialCount)
                {
                    SetStatus(remove ? "Этот участок уже снят." : "Этот участок уже выбран.");
                    return;
                }
                depthFaces.Clear(); depthFaces.UnionWith(selected);
                depthEstimate = estimate;
                if (estimate.HasValue && pendingDepthFit.Remove(activeDraft))
                {
                    quiet=true; try { DistributeGrade(activeDraft); } finally { quiet=false; }
                }
                Edited(); SyncDepthPicker();
                SetStatus(String.Format(Ru,"Выбрано граней: {0}. Можно изменить выделение или построить модель.",depthFaces.Count));
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (!closed && request==pickWork) SetStatus(ex.Message); }
            finally { if (pickWork==request) pickWork=null; request.Dispose(); }
        }

        static double EstimateDepth(Plate body, MeshData boundary, DepthSurface surface, CancellationToken token)
        {
            // Preview estimate only. The generated report measures depth throughout the volume.
            double maximum = 0;
            int stride=Math.Max(1,boundary.Vertices.Length/1024);
            for (int i=0;i<boundary.Vertices.Length;i+=stride) { token.ThrowIfCancellationRequested(); maximum=Math.Max(maximum,surface.Distance(boundary.Vertices[i])); }
            V3[] polygon=body.IsSolid?null:body.Outline;
            for(int x=0;x<7;x++) for(int y=0;y<7;y++) for(int z=0;z<7;z++)
            {
                token.ThrowIfCancellationRequested();
                var p=new V3(body.XMin+(body.XMax-body.XMin)*(x+.5)/7,body.YMin+(body.YMax-body.YMin)*(y+.5)/7,body.ZMin+(body.ZMax-body.ZMin)*(z+.5)/7);
                bool inside=body.IsSolid ? body.Solid.Contains(p) : true;
                if(polygon!=null) for(int i=0;i<polygon.Length && inside;i++)
                {
                    var a=polygon[i]; var b=polygon[(i+1)%polygon.Length];
                    inside=(b.X-a.X)*(p.Y-a.Y)-(b.Y-a.Y)*(p.X-a.X)>=0;
                }
                if(inside) maximum=Math.Max(maximum,surface.Distance(p));
            }
            return maximum;
        }

        DepthProfile ReadDepth(Spec spec,bool focus=true)
        {
            if (!ByDepth) return null;
            if (!stlMode || plate==null) throw new ArgumentException("Выберите замкнутую STL-деталь.");
            if (depthFaces.Count == 0) throw new ArgumentException("Укажите участок поверхности щелчком по исходной детали в 3D.");
            var p=new DepthProfile { FaceIndices=depthFaces.OrderBy(i=>i).ToArray(), Targets=ReadValues("Target",ZoneCount,"Пористость слоя",focus),
                Centers=ReadValues("Center",ZoneCount-1,"Глубина центра перехода",focus), Widths=ReadValues("Width",ZoneCount-1,"Ширина перехода",focus) };
            p.Validate(spec,plate); return p;
        }

        void UpdateDepthControls()
        {
            bool loaded = stlMode && plate != null;
            Find<CheckBox>("DepthPick").IsEnabled=loaded;
            Find<UniformGrid>("DepthActions").IsEnabled=loaded;
            Find<Button>("DepthClear").IsEnabled=depthFaces.Count>0;
            Find<Button>("DepthChooseStl").Content=loaded?"Заменить STL детали…":"Выбрать STL детали…";
            Find<TextBlock>("DepthSelectionInfo").Text=loaded?String.Format(Ru,"{0} · выбрано {1} из {2} граней",plateName,depthFaces.Count,plate.FaceCount):
                "Импортируйте замкнутую деталь. Нулевую глубину задаёт выбранный участок.";
            Find<TextBlock>("ModeHint").Text="Семейство " + Catalog.Name(selectedKind) +
                ". Глубина измеряется от точки внутри детали до ближайшей точки выбранного участка STL.";
            Find<TextBlock>("GradeTargetLabel").Text="Цели слоёв от поверхности вглубь, %";
            var fit=Find<Button>("GradeFit"); fit.Content="Разместить переходы по глубине"; fit.IsEnabled=depthEstimate.HasValue;
            var bands=Find<Grid>("GradeBands"); bands.Children.Clear(); bands.ColumnDefinitions.Clear();
            var hint=Find<TextBlock>("GradeSpan"); hint.ClearValue(TextBlock.ForegroundProperty);
            if (!loaded || depthFaces.Count==0) {hint.Text="Начните с выбора поверхности в окне 3D.";return;}
            try
            {
                var spec=ReadSpecFields(false); var p=ReadDepth(spec,false); p.ValidateResolution(spec,plate);
                hint.Text=depthEstimate.HasValue?String.Format(Ru,"Диапазон глубин по выборке: 0…{0:G4} мм. Центры отсчитываются от выбранного участка.",depthEstimate.Value):
                    "Центры переходов задаются глубиной от выбранного участка. Максимум вычисляется при построении.";
                if(depthEstimate.HasValue)
                {
                    var stops=GradeSection.StopsFor(0,depthEstimate.Value,p.Centers,p.Widths);
                    for(int i=0;i<stops.Length-1;i++)
                    {
                        if(stops[i+1]<=stops[i]) break;
                        bands.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(stops[i+1]-stops[i],GridUnitType.Star)});
                        var band=new Border{Background=GradeChart.BandBrush(i)};Grid.SetColumn(band,i);bands.Children.Add(band);
                    }
                }
            }
            catch(ArgumentException ex){hint.Text=ex.Message;hint.Foreground=Brushes.SaddleBrown;}
        }

        void ShowDepthReport(DepthProfile profile,DepthResult result,DepthSection section)
        {
            depthEstimate=result.MaximumDepthMm;
            UpdateDepthControls();
            Find<TextBlock>("GradeReportText").Text =
                Catalog.Name(selectedKind)+" · слои от поверхности · цели "+Measures(profile.Targets,"G4")+" % · по сетке "+Measures(result.PlateauPercent,"0.00")+" %"+
                "\nСтенка, мм  "+Measures(result.ThicknessMm,"0.###")+" · Оценка сходимости, п. п.  "+Measures(result.PlateauErrorPercent,"0.00");
            var host=Find<ContentControl>("GradeChartHost");
            host.Height=190;
            Find<Expander>("ProfileExpander").Header="Срез детали и профиль по глубине";
            host.Content=new DepthChart(section,result);
            Find<Border>("GradeReportPanel").Visibility=Visibility.Visible;
        }
    }
}
