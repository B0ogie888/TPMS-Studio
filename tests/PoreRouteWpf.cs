using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static void PickPore(Preview view,Point pixel)
    {
        // Exercise the same 2D mouse-position to 3D ray/active-plane intersection
        // used on MouseUp. No world coordinates are injected into the selection.
        typeof(Preview).GetMethod("PickPoreAt",Private).Invoke(view,new object[]{pixel});
    }

    static async Task<PoreRouteResult> RunPoreQuery(Studio ui,double requested,ClearanceStatus expected)
    {
        Control<TextBox>(ui,"PoreDiameter").Text=requested.ToString("R",CultureInfo.GetCultureInfo("ru-RU"));
        var timer=Stopwatch.StartNew();
        Click(ui,"PoreRun");
        await Until(()=>Field<object>(ui,"poreWork")==null,"Pore query timed out.",12);
        var result=Field<PoreRouteResult>(ui,"poreResult");
        string verdict=Control<TextBlock>(ui,"PoreVerdict").Text;
        string details=Control<TextBlock>(ui,"PoreDetails").Text;
        Require(result!=null && result.Classify(requested)==expected && verdict==(expected==ClearanceStatus.Pass ?
            "Шар проходит через поры" : "Шар этого диаметра не проходит"),"Pore diameter "+requested+": "+verdict+" "+details);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,"Pore WPF {0:R} mm: {1}, lower {2:R}, upper {3:R}, {4} points, {5:F1}s.",
            requested,verdict,result.LowerDiameterMm,result.UpperDiameterMm,result.Path.Length,timer.Elapsed.TotalSeconds));
        return result;
    }

    static async Task CheckPoreRoute(string[] args)
    {
        const string bridgeHash="17eaa52cacb412f483cda96665cb0c99fca026635032a1cdacebb4a5ffe3aca0";
        var invariant=CultureInfo.InvariantCulture;
        string scratch=args[2], artifacts=args[3]=="--no-artifacts" ? null : args[3];
        double pass=double.Parse(args[4],invariant), fail=double.Parse(args[5],invariant);
        var ui=new Studio(args[0]);
        var window=ui.Window;
        window.ShowActivated=false; window.ShowInTaskbar=false;
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=SystemParameters.VirtualScreenLeft-window.Width-100; window.Top=SystemParameters.VirtualScreenTop;
        window.Show();
        try
        {
            await Until(()=>Control<Button>(ui,"PoreOpen").IsVisible && Control<Button>(ui,"ExportButton").IsEnabled,"Source sleeve not built.",5);
            Control<CheckBox>(ui,"MorphBridgeBand").IsChecked=true;
            Click(ui,"BuildButton");
            await Until(()=>Field<object>(ui,"job")==null && Control<Button>(ui,"PoreOpen").IsVisible,"Bridged sleeve not built.",5);
            string stl=Path.Combine(artifacts ?? scratch,"pore-bridged.stl");
            Require(Field<MeshData>(ui,"mesh").Indices.Length/3==345590,"Pore analysis is not testing the bridged control sleeve.");
            Click(ui,"PoreOpen");
            var view=Field<Preview>(ui,"preview");
            window.UpdateLayout();
            Point middle=new Point(view.ActualWidth/2,view.ActualHeight/2);
            var ports=Control<TextBlock>(ui,"PorePorts");
            var run=Control<Button>(ui,"PoreRun");
            Require(!run.IsEnabled,"A calculation with missing ports must be disabled.");
            // A disk and a perpendicular exit, followed by cancellation.
            Control<ComboBox>(ui,"PoreAxis").SelectedIndex=0;
            Control<RadioButton>(ui,"PoreDisk").IsChecked=true;
            Click(ui,"ViewTop");
            PickPore(view,middle);
            Require(!run.IsEnabled && Control<TextBlock>(ui,"PorePickHint").Text.Contains("ребра"),"Edge-on section accepted a pick.");
            Click(ui,"ViewIso");
            PickPore(view,middle);
            Require(!run.IsEnabled && ports.Text.Contains("круг R") && Control<TextBlock>(ui,"PoreEditing").Text=="Срез выхода",
                "The picked circular inlet did not advance to the outlet.");
            Control<ComboBox>(ui,"PoreAxis").SelectedIndex=1;
            Control<RadioButton>(ui,"PoreDisk").IsChecked=true;
            PickPore(view,middle);
            Require(run.IsEnabled && ports.Text.Contains("Вход: X =") && ports.Text.Contains("Выход: Y ="),"Perpendicular port picking failed.");
            Click(ui,"PoreRun"); Click(ui,"PoreCancel");
            Require(Field<object>(ui,"poreWork")==null && Field<object>(ui,"poreResult")==null,"Canceled query kept its state.");

            Click(ui,"PorePreset");
            Require(run.IsEnabled && ports.Text.Contains("Z = 3 мм") && ports.Text.Contains("Z = 9 мм"),"Wrong transition cuts.");
            Click(ui,"ViewTop");
            foreach (string port in new[]{"PoreIn","PoreOut"})
            {
                Click(ui,port);
                Control<RadioButton>(ui,"PoreDisk").IsChecked=true;
                Control<RadioButton>(ui,"PoreWhole").IsChecked=true;
                PickPore(view,new Point(1,1));
                Require(!run.IsEnabled,"A miss outside the section selected a port.");
                PickPore(view,middle);
                Require(run.IsEnabled,"Did not select the active, overlapping full section.");
            }
            Click(ui,"ViewIso");
            var result=await RunPoreQuery(ui,pass,ClearanceStatus.Pass);
            Require(result.Path.Length>1 && result.Path[0].Z==3 && result.Path[result.Path.Length-1].Z==9 &&
                Control<Button>(ui,"PoreFocus").IsVisible,"Missing displayed path on the requested sections.");
            var displayed=Field<MorphClearanceResult>(view,"shownPath");
            Require(displayed!=null && Object.ReferenceEquals(displayed.Path,result.Path),"Renderer is not displaying the solver witness.");
            if (artifacts!=null)
            {
                using (var file=new StreamWriter(Path.Combine(artifacts,"pore-path.csv"),false,new UTF8Encoding(false)))
                {
                    file.WriteLine("x_mm,y_mm,z_mm");
                    foreach (V3 p in result.Path) file.WriteLine(string.Format(invariant,"{0:R},{1:R},{2:R}",p.X,p.Y,p.Z));
                }
            }
            Click(ui,"PoreFocus"); Require(Field<bool>(view,"pathFocus"),"Could not focus on the pore bottleneck.");
            Click(ui,"PoreOverview");
            var excluded=await RunPoreQuery(ui,fail,ClearanceStatus.Fail);
            Require(excluded.Path.Length>=2 && excluded.LowerDiameterMm>=pass,"Rejecting a diameter lost the certified route.");
            Snapshot(ui,artifacts,"pore-exclusion");
            await RunPoreQuery(ui,pass,ClearanceStatus.Pass);
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"pore-path");
            // Select circular windows around the independently found endpoints using
            // an actual top-view screen ray for each Z section. The XY camera basis
            // in this view is +X right, +Y up, with the model bounding-box centre as origin.
            Click(ui,"ViewTop");
            var spec=ProjectFile.Read(args[0]).ToSpec();
            var camera=Field<OrthographicCamera>(view,"camera");
            var ends=new[]{result.Path[0],result.Path[result.Path.Length-1]};
            for (int i=0;i<2;i++)
            {
                Click(ui,i==0 ? "PoreIn" : "PoreOut");
                Control<RadioButton>(ui,"PoreDisk").IsChecked=true;
                double scale=view.ActualWidth/camera.Width;
                Point pixel=new Point(view.ActualWidth*.5+(ends[i].X-(spec.XMin+spec.XMax)*.5)*scale,
                    view.ActualHeight*.5-(ends[i].Y-(spec.YMin+spec.YMax)*.5)*scale);
                PickPore(view,pixel);
            }
            Click(ui,"ViewIso");
            Click(ui,"PoreIn");
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"pore-ports");
            var local=await RunPoreQuery(ui,.5,ClearanceStatus.Pass);
            for (int i=0;i<2;i++)
            {
                var p=local.Path[i==0 ? 0 : local.Path.Length-1];
                double x=p.X-ends[i].X, y=p.Y-ends[i].Y;
                Require(p.Z==ends[i].Z && x*x+y*y<=2.25000001,"Route bypassed a 3D-picked local window.");
            }
            Click(ui,"PoreIn");
            Control<TextBox>(ui,"PorePosition").Text="4";
            Require(!run.IsEnabled && Field<object>(ui,"poreResult")==null && Field<object>(view,"shownPath")==null,
                "Changing a port kept a route for an obsolete section.");
            Click(ui,"PoreClose");
            Require(Control<ScrollViewer>(ui,"ParameterScroll").IsVisible && ExportDigest(ui,stl)==bridgeHash,"Inspection modified the exported sleeve.");
        }
        finally { window.Hide(); }
    }
}
