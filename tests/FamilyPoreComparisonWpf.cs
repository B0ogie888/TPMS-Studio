using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using TpmsStudio;

internal static partial class MorphDiagnosticsWpf
{
    static async Task CheckPairPoresUi(Studio ui)
    {
        var expander = Control<Expander>(ui,"PairPorePanel");
        Require(expander.IsVisible,"Cannot find shared pore comparison for a finished pair.");
        expander.IsExpanded = true;
        expander.BringIntoView();
        await Dispatcher.Yield(DispatcherPriority.Render);
        var inAxis = Control<ComboBox>(ui,"PairPoreInAxis");
        var outAxis = Control<ComboBox>(ui,"PairPoreOutAxis");
        var inPos = Control<TextBox>(ui,"PairPoreInPosition");
        var outPos = Control<TextBox>(ui,"PairPoreOutPosition");
        var diameter = Control<TextBox>(ui,"PairPoreDiameter");
        Require(Equals(inAxis.SelectedItem,GradingAxis.Z) && Equals(outAxis.SelectedItem,GradingAxis.Z) &&
                inPos.Text == "3" && outPos.Text == "9","Wrong default planes for the control sleeve.");
        diameter.Text = "2,0";
        outPos.Text = "3";
        Require(!Control<Button>(ui,"PairPoreRun").IsEnabled,"Coincident whole ports were accepted.");
        outPos.Text = "9";
        Click(ui,"PairPoreRun");
        Click(ui,"PairPoreCancel");
        Require(Control<Button>(ui,"PairPoreRun").IsEnabled &&
                Field<FamilyPoreComparison>(ui,"pairPoreProof") == null,"A cancelled pore search leaked a verdict.");
        Click(ui,"PairPoreRun");
        await Until(() => Field<FamilyPoreComparison>(ui,"pairPoreProof") != null || !Control<Button>(ui,"PairPoreCancel").IsVisible,
                    "Pair search did not stop.",6);
        var proof = Field<FamilyPoreComparison>(ui,"pairPoreProof");
        Require(proof != null,"No certified results: " + Control<TextBlock>(ui,"PairPoreHint").Text);
        var models = Field<FamilyComparisonResult>(ui,"pairPoreModels");
        var results = new[] {proof.First,proof.Second};
        var samples = new[] {models.First,models.Second};
        var views = Field<Preview[]>(ui,"pairPreviews");
        for (int i = 0; i < 2; i++)
        {
            var measured = results[i];
            var sample = samples[i];
            bool isI2Y = sample.Kind == SurfaceKind.I2Y;
            Require(isI2Y || sample.Kind == SurfaceKind.SchwarzP,"Unexpected control family for shared pores.");
            var expected = isI2Y ? ClearanceStatus.Fail : ClearanceStatus.Pass;
            Require(measured.Classify(2) == expected && measured.LowerDiameterMm > 0 &&
                    measured.UpperDiameterMm >= measured.LowerDiameterMm, "Wrong Ø2 mm evidence for " + sample.Kind);
            Require(Field<MorphClearanceResult>(views[i],"shownPath").Path == measured.Path &&
                    measured.Path[0].Z == 3 && measured.Path[measured.Path.Length-1].Z == 9,
                    "Path missing from the correct 3D scene or wrong shared endpoints.");
            string key = i == 0 ? "PairPoreFirst" : "PairPoreSecond";
            Require(Control<TextBlock>(ui,key).Text.Contains(isI2Y ? "не проходит" : "— проходит") &&
                    Control<TextBlock>(ui,key+"Bounds").Text.Contains("Верхняя граница"),"Missing verdict or bounds.");
            Console.WriteLine("Shared Z = 3..9 mm, {0}: Ø2 mm {1}, [{2:R}, {3:R}] mm, {4} points.",
                sample.Kind,expected,measured.LowerDiameterMm,measured.UpperDiameterMm,measured.Path.Length);
        }
        double between = (proof.First.LowerDiameterMm + proof.First.UpperDiameterMm)/2;
        diameter.Text = between.ToString("R",System.Globalization.CultureInfo.InvariantCulture);
        Require(proof.First.Classify(between) == ClearanceStatus.Uncertain &&
                Control<TextBlock>(ui,"PairPoreFirst").Text.Contains("пока не подтверждён"),
                "An unresolved diameter became a definite verdict.");
        diameter.Text = "2,0";
    }
}
