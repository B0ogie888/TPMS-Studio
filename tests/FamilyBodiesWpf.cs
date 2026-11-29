using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task<FamilyComparisonResult> EditComparisonBodies(Studio ui, string action)
    {
        var before = Field<FamilyComparisonResult>(ui, "pairResult");
        Click(ui, action);
        await Until(() => Field<object>(ui, "pairBodyEditWork") == null, "Body edit timed out.");
        var after = Field<FamilyComparisonResult>(ui, "pairResult");
        Require(after != null && after != before, "Body selection was not applied: " + action);
        return after;
    }

    static async Task SelectComparedBody(Studio ui, int row, int side)
    {
        var list = Control<ListBox>(ui, "PairBodyList");
        list.SelectedIndex = row;
        await Until(() => Field<object>(ui, "pairBodyHighlightWork") == null, "Body highlight timed out.");
        var preview = Field<Preview[]>(ui, "pairPreviews")[side];
        var selected = Field<object>(preview, "selectedRemoved");
        Require(selected != null && (int)selected.GetType().GetProperty("Id").GetValue(selected, null) == row + 1,
            "The 3D overlay does not contain the selected body " + (row + 1));
    }

    static async Task CheckComparedBodies(Studio ui, FamilyComparisonResult full, string artifacts, string scratch, string initialExport)
    {
        var list = Control<ListBox>(ui, "PairBodyList");
        var panel = Control<Border>(ui, "PairBodyPanel");
        Click(ui, "PairBodiesA");
        Require(panel.IsVisible && list.Items.Count == 4, "I2Y should list four bodies in descending volume.");
        for (int i = 0; i < 4; i++) await SelectComparedBody(ui, i, 0);
        if (artifacts != null)
        {
            await SelectComparedBody(ui,1,0);
            ui.Window.Width = 1240; ui.Window.Height = 940;
            Control<ScrollViewer>(ui,"PairScroll").ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"comparison-body-selection");
            await SelectComparedBody(ui,3,0);
        }
        var removed = await EditComparisonBodies(ui, "PairBodyDelete");
        Require(removed.First.BodyCount == 3 && !removed.First.IsBodyKept(4) && ReferenceEquals(removed.Second, full.Second),
            "Removing the smallest body modified the wrong geometry.");
        Require(Field<FamilyPoreComparison>(ui,"pairPoreProof") == null, "Stale pore result survived deletion.");
        await SelectComparedBody(ui, 3, 0);
        var returned = await EditComparisonBodies(ui, "PairBodyDelete");
        Require(returned.First.BodyCount == 4 && returned.First.IsBodyKept(4), "Returning one body failed.");
        Require(!Control<TextBlock>(ui,"PairSelectionNote").IsVisible, "Complete body selection still shows an exit notice.");
        await SelectComparedBody(ui, 3, 0);
        var smallest = await EditComparisonBodies(ui, "PairBodyKeep");
        Require(smallest.First.BodyCount == 1 && Math.Abs(smallest.First.MaterialMm3 - .00028079737) < 1e-8 &&
            smallest.First.PorosityPercent < 100, "A retained micro-fragment was rounded away.");
        await EditComparisonBodies(ui,"PairBodyRestore");
        await SelectComparedBody(ui, 0, 0);
        await EditComparisonBodies(ui, "PairBodyDelete");
        var remainingLargest = await EditComparisonBodies(ui, "PairBodyLargest");
        Require(remainingLargest.First.BodyCount == 1 && remainingLargest.First.IsBodyKept(2),
            "Keep largest unexpectedly brought back a deleted body.");
        await EditComparisonBodies(ui, "PairBodyRestore");
        await SelectComparedBody(ui, 1, 0);
        var secondOnly = await EditComparisonBodies(ui, "PairBodyKeep");
        Require(secondOnly.First.BodyCount == 1 && secondOnly.First.IsBodyKept(2) &&
            Math.Abs(secondOnly.First.MaterialMm3 - 404.181881) < .001, "Keep selected retained the wrong body.");
        Require(!Control<Button>(ui,"PairBodyDelete").IsEnabled, "The last body can be deleted.");
        await EditComparisonBodies(ui, "PairBodyRestore");
        await SelectComparedBody(ui, 2, 0);
        var largest = await EditComparisonBodies(ui, "PairBodyLargest");
        Require(Control<TextBlock>(ui,"PairSelectionNote").IsVisible, "Filtered bodies were missing the export-before-exit notice.");
        Require(largest.First.BodyCount == 1 && largest.First.IsBodyKept(1) &&
            Math.Abs(largest.First.MaterialMm3 - 413.863029) < .001 &&
            Math.Abs(largest.First.PorosityPercent - 84.779532) < .0005, "Incorrect metrics for cleaned I2Y.");
        Require(ReferenceEquals(largest.Second,full.Second), "Cleanup changed the other side of the comparison.");
        var destination = Path.Combine(artifacts ?? scratch, "I2Y-largest.stl");
        var restoredFile = Path.Combine(scratch, "restored-comparison.stl");
        try
        {
            Require(ExportPairResult(ui,true,destination), "Cleaned export unavailable.");
            await SelectComparedBody(ui, 0, 0);
            ui.Window.Width = 1240; ui.Window.Height = 940;
            Control<ScrollViewer>(ui, "PairScroll").ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui, artifacts, "comparison-bodies");
            Click(ui,"PairBodyClose");
            var porePanel = Control<Expander>(ui,"PairPorePanel");
            porePanel.IsExpanded = true;
            Require(Control<TextBox>(ui,"PairPoreInPosition").Text == "3" && Control<TextBox>(ui,"PairPoreOutPosition").Text == "9",
                "Cleanup lost the comparison cross-sections.");
            Click(ui,"PairPoreRun");
            await Until(() => Field<object>(ui,"pairPoreWork") == null, "Cleaned pore check timed out.", 6);
            var proof = Field<FamilyPoreComparison>(ui,"pairPoreProof");
            Require(proof != null && proof.First.Classify(2) == ClearanceStatus.Pass && proof.Second.Classify(2) == ClearanceStatus.Pass &&
                proof.First.LowerDiameterMm > 2.6, "Edited geometry was not used by the pore comparison.");
            Console.WriteLine("Largest I2Y: {0:R} mm3, {1:R}% void, {2} body, passage for Ø2 at least {3:R} mm.",
                largest.First.MaterialMm3, largest.First.PorosityPercent, largest.First.BodyCount, proof.First.LowerDiameterMm);
            if (artifacts != null) SavePairPath(artifacts,"I2Y-largest-route",proof.First);
            Click(ui,"PairBodiesB");
            Require(list.Items.Count == 1, "The other family's inspector shows the wrong inventory.");
            await SelectComparedBody(ui,0,1);
            Require(!Control<Button>(ui,"PairBodyDelete").IsEnabled, "Schwarz P allowed removing its only body.");
            Click(ui,"PairBodiesA");
            await EditComparisonBodies(ui,"PairBodyRestore");
            Require(ExportPairResult(ui,true,restoredFile) &&
                File.ReadAllBytes(initialExport).SequenceEqual(File.ReadAllBytes(restoredFile)), "Restore all changed the original STL.");
            Click(ui,"PairBodyClose");
        }
        finally
        {
            File.Delete(restoredFile);
            if (artifacts == null) File.Delete(destination);
        }
    }

    static async Task CheckNewComparedFamilies(Studio ui, string artifacts)
    {
        Click(ui, "EditorPairOpen");
        Control<ComboBox>(ui,"PairFirst").SelectedValue = SurfaceKind.SchwarzCLP;
        Control<ComboBox>(ui,"PairSecond").SelectedValue = SurfaceKind.PMY;
        Control<TextBox>(ui,"PairPeriod").Text = "8";
        Control<TextBox>(ui,"PairTarget").Text = "70";
        Click(ui, "PairBuild");
        await Until(() => Field<object>(ui,"pairBuildWork") == null, "The new catalog pair did not finish.", 6);
        var pair = Field<FamilyComparisonResult>(ui,"pairResult");
        Require(pair != null && pair.First.Kind == SurfaceKind.SchwarzCLP && pair.Second.Kind == SurfaceKind.PMY,
            "New catalog families could not be compared on the sleeve: " + Control<TextBlock>(ui,"PairStatus").Text);
        foreach (var sample in new[]{pair.First,pair.Second})
        {
            Require(sample.BodyCount > 0 && Math.Abs(sample.PorosityPercent - 70) < .11,
                "Invalid sleeve fit for " + sample.Kind);
            Console.WriteLine("{0} at N24, P8: material {1:R} mm3, porosity {2:R}%, bodies {3}.",
                sample.Kind,sample.MaterialMm3,sample.PorosityPercent,sample.BodyCount);
            if (artifacts != null) Require(ExportPairResult(ui,sample == pair.First,
                Path.Combine(artifacts,sample.Kind + ".stl")), "Could not export " + sample.Kind);
        }
        if (artifacts != null)
        {
            Control<ScrollViewer>(ui,"PairScroll").ScrollToTop();
            await Dispatcher.Yield(DispatcherPriority.Render);
            Snapshot(ui,artifacts,"family-comparison-new");
        }
        Require(pair.First.BodyCount == 1 && pair.Second.BodyCount == 3, "Unexpected Schwarz CLP or PMY sleeve topology.");
        Click(ui,"PairBodiesB");
        var cleaned = await EditComparisonBodies(ui,"PairBodyLargest");
        Require(cleaned.Second.BodyCount == 1 && ReferenceEquals(cleaned.First,pair.First) &&
            Math.Abs(cleaned.Second.PorosityPercent - pair.Second.PorosityPercent) < .00001,
            "Removing PMY debris also removed substantial material.");
        Require(Control<TextBlock>(ui,"PairKeptB").Text.Contains("99,9999975"),
            "The PMY debris was lost in rounding in the displayed retained material percentage.");
        if (artifacts != null)
            Require(ExportPairResult(ui,false,Path.Combine(artifacts,"PMY-largest.stl")), "Could not export cleaned PMY.");
        Click(ui,"PairBodyClose");
        Click(ui,"PairBack");
    }
}
