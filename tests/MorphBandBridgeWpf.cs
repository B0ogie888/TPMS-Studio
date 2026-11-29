using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static readonly CultureInfo BandCulture = CultureInfo.GetCultureInfo("ru-RU");
    const string BandNumber = @"(\d+(?:,\d+)?(?:[Ee][-+]?\d+)?)";

    static double[] ReportValues(string report,string pattern)
    {
        var m=Regex.Match(report,pattern);
        Require(m.Success,"Missing measurement in the WPF report: "+report);
        return m.Groups.Cast<Group>().Skip(1).Select(g => double.Parse(g.Value,BandCulture)).ToArray();
    }

    static async Task AwaitBandBuild(Studio ui,MeshData previous)
    {
        var status=Control<TextBlock>(ui,"Status");
        var export=Control<Button>(ui,"ExportButton");
        await Until(() => Field<object>(ui,"job")==null &&
            (export.IsEnabled || status.Text.StartsWith("Построение не выполнено")), "Band construction timed out.",12);
        Require(export.IsEnabled && status.Text.StartsWith("Модель готова") && !Field<bool>(ui,"stale") &&
            !ReferenceEquals(previous,Field<MeshData>(ui,"mesh")), "Missing newly built mesh: "+status.Text);
    }

    // Independent of the formation code. Clip each oriented STL triangle at a Z plane and
    // integrate vertical flux over the surviving polygon. The cap at the cut contributes zero.
    static double MaterialAbove(MeshData mesh,double z)
    {
        double volume=0;
        var poly=new V3[4];
        for (int face=0;face<mesh.Indices.Length;face+=3)
        {
            var p=mesh.Vertices[mesh.Indices[face+2]];
            int count=0;
            for (int j=0;j<3;j++)
            {
                var q=mesh.Vertices[mesh.Indices[face+j]];
                if ((p.Z>z)!=(q.Z>z))
                {
                    double t=(z-p.Z)/(q.Z-p.Z);
                    poly[count++]=new V3(p.X+t*(q.X-p.X),p.Y+t*(q.Y-p.Y),z);
                }
                if (q.Z>z) poly[count++]=q;
                p=q;
            }
            for (int i=2;i<count;i++)
            {
                V3 a=poly[0],b=poly[i-1],c=poly[i];
                double twiceArea=(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
                volume+=twiceArea*((a.Z-z)+(b.Z-z)+(c.Z-z))/6;
            }
        }
        return volume;
    }

    static double[] BandVolumes(Plate body,double left,double right)
    {
        MeshData boundary=body.BoundaryMesh;
        double aboveLeft=MaterialAbove(boundary,left), aboveRight=MaterialAbove(boundary,right);
        return new[]{body.VolumeMm3-aboveLeft, aboveLeft-aboveRight, aboveRight};
    }

    static void VerifyBandReport(Studio ui,Plate exported,Plate source,MorphProfile profile,double originalVolume)
    {
        string report=Control<TextBlock>(ui,"GradeReportText").Text;
        var counts=ReportValues(report,@"Полоса без плато: тел до соединения — (\d+), после — (\d+)\. Добавлено перемычек — (\d+), объём добавленного материала — "+BandNumber);
        Require(counts[0]==15 && counts[1]==1 && counts[2]>0 && counts[3]>0,"Unexpected band counts or added volume: "+report);
        double added=exported.VolumeMm3-originalVolume;
        Require(Math.Abs(added-counts[3])<=Math.Max(2e-7,Math.Abs(added)*5.1e-5),
            "Added material in the WPF report differs from the two binary STLs: "+added+" vs "+counts[3]);
        var plateaus=ReportValues(report,"по сетке "+BandNumber+" / "+BandNumber+" %");
        var band=ReportValues(report,"Пористость перехода "+BandNumber+" %");
        var displayed=new[]{plateaus[0],band[0],plateaus[1]};
        double left=profile.Center-profile.Width/2, right=profile.Center+profile.Width/2;
        var domain=BandVolumes(source,left,right);
        var material=BandVolumes(exported,left,right);
        for (int i=0;i<3;i++)
        {
            double measured=100*(1-material[i]/domain[i]);
            Require(Math.Abs(measured-displayed[i])<=.0051 && Math.Abs(measured-profile.TargetPercent)<=1.0001,
                "STL regional porosity "+i+" differs from its displayed value or target: "+measured+" vs "+displayed[i]);
        }
        double whole=100*(1-exported.VolumeMm3/source.VolumeMm3);
        double total=double.Parse(Control<TextBlock>(ui,"PorosityStat").Text.Trim().TrimEnd('%'),BandCulture);
        Require(Math.Abs(whole-total)<=.0051,"Total displayed porosity differs from binary STL.");
        int faces=int.Parse(Control<TextBlock>(ui,"FacesStat").Text,NumberStyles.Number,BandCulture);
        Require(faces==exported.FaceCount,"Triangle count shown in WPF differs from binary STL.");
        Console.WriteLine("Band report: "+report);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,"STL: {0} facets, {1:R} mm3, {2:R}% porosity.",faces,exported.VolumeMm3,whole));

        var global=ReportValues(report,@"Тел до отбора — (\d+), в готовом STL — (\d+)\. Исключено тел — (\d+), их объём — "+BandNumber);
        Require(global[1]==1 && global[0]-global[1]==global[2],"Inconsistent whole-body inventory.");
        if (global[2]==0) { Require(!Control<Button>(ui,"RemovedOpen").IsVisible,"Unexpected discarded parts."); return; }
        Click(ui,"RemovedOpen");
        var list=Control<ListBox>(ui,"RemovedList");
        Require(list.Items.Count==global[2],"Discarded body count and list disagree.");
        double sum=0,previous=double.PositiveInfinity;
        for (int i=0;i<list.Items.Count;i++)
        {
            object part=list.Items[i];
            double volume=ItemValue<double>(part,"VolumeMm3");
            Require(ItemValue<int>(part,"Id")==i+1 && ItemValue<int>(part,"TriangleCount")>0 &&
                volume>0 && volume<=previous,"Discarded body identifiers, volumes or facets are invalid.");
            sum+=volume; previous=volume;
        }
        Require(Math.Abs(sum-global[3])<Math.Max(1e-10,sum*5.1e-5),"Reported discarded volume differs from the list.");
        Click(ui,"RemovedClose");
    }

    static async Task CheckBridgeBand(string[] args)
    {
        string project=args[0],scratch=args[2],artifacts=args.Length>3 ? args[3] : null;
        string destination=artifacts ?? scratch;
        string saved=Path.Combine(destination,"bridged.tpms.json"), first=Path.Combine(destination,"bridged.stl");
        var original=ProjectFile.Read(project);
        var profile=original.RestoreMorph();
        Require(original.version==10 && profile.ConnectedOnly && !profile.BridgeBand && profile.Axis==GradingAxis.Z &&
            profile.FromKind==SurfaceKind.IWP && profile.ToKind==SurfaceKind.FischerKochS && profile.Center==6 &&
            profile.Width==6 && profile.TargetPercent==70 && original.samplesPerPeriod==24,"Wrong reference project.");
        var ui=new Studio(project);
        var window=ui.Window;
        window.ShowActivated=false; window.ShowInTaskbar=false;
        window.Width=1440; window.Height=960;
        window.WindowStartupLocation=WindowStartupLocation.Manual;
        window.Left=SystemParameters.VirtualScreenLeft-window.Width-100; window.Top=SystemParameters.VirtualScreenTop;
        window.Show();
        try
        {
            await AwaitBandBuild(ui,null);
            var bridge=Control<CheckBox>(ui,"MorphBridgeBand");
            var whole=Control<CheckBox>(ui,"MorphConnectedOnly");
            Require(bridge.IsVisible && bridge.IsChecked==false && whole.IsChecked==true &&
                !Control<TextBlock>(ui,"GradeReportText").Text.Contains("Полоса без плато"),"Bridge mode leaked into the old project.");
            string unmodified=Path.Combine(scratch,"before.stl");
            CheckExport(ui,unmodified);
            double originalVolume=Plate.ReadStl(unmodified).VolumeMm3;
            var previous=Field<MeshData>(ui,"mesh");
            bridge.IsChecked=true;
            Require(whole.IsChecked==true && !whole.IsEnabled && !Control<Button>(ui,"ExportButton").IsEnabled &&
                Control<TextBlock>(ui,"MorphBridgeHint").IsVisible,"Opt-in failed to invalidate the previous geometry.");
            Click(ui,"BuildButton");
            Require(Field<object>(ui,"job")!=null,"No new construction was scheduled.");
            await AwaitBandBuild(ui,previous);
            var scroll=Control<ScrollViewer>(ui,"ParameterScroll");
            var mode=Control<Grid>(ui,"MorphFamilies");
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset+mode.TranslatePoint(new Point(),scroll).Y-75);
            window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"bridge-band");
            string firstHash=ExportDigest(ui,first);
            Require(firstHash!=ConnectedFile,"Bridge build returned the old STL.");
            var source=Field<Plate>(ui,"plate");
            Require(source.FaceCount==224740,"Wrong source lattice.");
            VerifyBandReport(ui,Plate.ReadStl(first),source,profile,originalVolume);
            string originalReport=Control<TextBlock>(ui,"GradeReportText").Text;

            // Set the destination normally chosen in Save As; the actual Save button serializes the current controls.
            typeof(Studio).GetField("projectPath",Private).SetValue(ui,saved);
            Click(ui,"SaveButton");
            var restored=ProjectFile.Read(saved);
            Require(restored.version==11 && restored.RestoreMorph().BridgeBand && restored.RestoreMorph().ConnectedOnly,
                "WPF Save did not write a portable v11 band project.");
            var load=typeof(Studio).GetMethod("LoadFileAsync",Private);
            bridge.IsChecked=false;
            Require(await (Task<bool>)load.Invoke(ui,new object[]{saved,null}),"Could not reopen the saved project.");
            Require(bridge.IsChecked==true && whole.IsChecked==true && !whole.IsEnabled &&
                !Control<Button>(ui,"ExportButton").IsEnabled,"Reopening did not restore the band settings or invalidate geometry.");
            previous=Field<MeshData>(ui,"mesh");
            Click(ui,"BuildButton");
            await AwaitBandBuild(ui,previous);
            Require(Control<TextBlock>(ui,"GradeReportText").Text==originalReport,"Results changed after reopening.");
            string second=Path.Combine(scratch,"reopened.stl");
            Require(ExportDigest(ui,second)==firstHash && File.ReadAllBytes(first).SequenceEqual(File.ReadAllBytes(second)),
                "Reopened project did not reproduce the exact binary STL.");
            Console.WriteLine("WPF bridge-band v11 round-trip passed. STL SHA256 "+firstHash);
        }
        finally { window.Hide(); }
    }
}
