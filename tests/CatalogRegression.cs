using System;
using System.Collections.Generic;
using System.Linq;
using TpmsStudio;

internal static class CatalogRegression
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    internal static void Run()
    {
        const string legacyGroup = "Акустика помещений";
        Check(Catalog.NormalizeGroup(legacyGroup) == Catalog.Acoustics &&
              !Catalog.Groups.Contains(legacyGroup) && Catalog.Groups.Contains("Акустика"),
              "Acoustic category migration failed.");
        Check(Catalog.Groups.Distinct().Count() == Catalog.Groups.Length, "Duplicate catalog group.");

        var kinds = (SurfaceKind[])Enum.GetValues(typeof(SurfaceKind));
        var all = Catalog.ForGroup(Catalog.All);
        Check(all.Length == kinds.Length && new HashSet<SurfaceKind>(all).SetEquals(kinds),
              "The full catalog must list every supported geometry once.");

        var mechanics = new[]{SurfaceKind.Neovius,SurfaceKind.IWP,SurfaceKind.Diamond,SurfaceKind.Lidinoid,
                             SurfaceKind.FischerKochS,SurfaceKind.FRD,SurfaceKind.I2Y,SurfaceKind.SchwarzCLP,SurfaceKind.PMY};
        var biomaterials = new[]{SurfaceKind.Gyroid,SurfaceKind.Diamond,SurfaceKind.SchwarzP,SurfaceKind.IWP,SurfaceKind.FischerKochS,SurfaceKind.SplitP};
        var acoustics = new[]{SurfaceKind.Diamond,SurfaceKind.Gyroid,SurfaceKind.SchwarzP,SurfaceKind.FRD,SurfaceKind.SplitP};
        Check(Catalog.ForGroup(Catalog.Mechanics).SequenceEqual(mechanics), "Mechanical shortlist changed.");
        Check(Catalog.ForGroup(Catalog.Biomaterials).SequenceEqual(biomaterials), "Biomaterials shortlist changed.");
        Check(Catalog.ForGroup(Catalog.Acoustics).SequenceEqual(acoustics), "Acoustic shortlist changed.");
        Check(Catalog.ForGroup(legacyGroup).SequenceEqual(acoustics), "Legacy acoustic shortlist differs.");
        Check(!Catalog.ForGroup(Catalog.Acoustics).Contains(SurfaceKind.Neovius) && all.Contains(SurfaceKind.Neovius),
              "Removing an old category member must keep the saved surface available in the full catalog.");

        var guides = new HashSet<string>();
        var groupNotes = new HashSet<string>();
        var internationalNames = new HashSet<string>();
        foreach (SurfaceKind kind in all)
        {
            Check(internationalNames.Add(Catalog.Name(kind)) && !String.IsNullOrWhiteSpace(Catalog.RussianName(kind)),
                  "Missing or duplicate catalog name for " + kind);
        }
        foreach (string group in Catalog.Groups)
        {
            var members = Catalog.ForGroup(group);
            Check(members.Length == members.Distinct().Count(), "Duplicate family in " + group);
            Check(groupNotes.Add(Catalog.GroupGuide(group)) && !String.IsNullOrWhiteSpace(Catalog.GroupGuide(group)),
                  "Missing or duplicate group description.");
            foreach (SurfaceKind kind in all)
            {
                Uri source;
                string detail = Catalog.Guide(kind,group);
                Check(!String.IsNullOrWhiteSpace(Catalog.Note(kind,group)) &&
                      !String.IsNullOrWhiteSpace(detail) && detail.Contains("\n\n") && guides.Add(detail) &&
                      Uri.TryCreate(Catalog.Source(kind,group), UriKind.Absolute, out source) &&
                      source.Scheme == Uri.UriSchemeHttps && source.Host == "doi.org",
                      "Incomplete or duplicated guidance for " + kind + " / " + group);
            }
        }
        var allCases = StructureAdvisor.Groups.SelectMany(StructureAdvisor.ForGroup).ToArray();
        Check(StructureAdvisor.Groups.SequenceEqual(Catalog.Groups.Skip(1)), "Missing application area in the guide.");
        Check(allCases.Select(c => c.Task).Distinct().Count() == allCases.Length, "Ambiguous guide task.");
        Check(new HashSet<SurfaceKind>(allCases.SelectMany(c => c.Families)).SetEquals(all),
              "A catalog family is missing from the comparison guide.");
        foreach (string group in StructureAdvisor.Groups)
        {
            var cases = StructureAdvisor.ForGroup(group);
            Check(cases.Length >= 2, "Missing alternative tasks for " + group);
            foreach (var item in cases)
            {
                Check(item.Families.Length >= 2 && item.Families.Distinct().Count() == item.Families.Length
                      && item.Families.All(all.Contains), "Invalid comparison group for " + item.Task);
                Uri source;
                Check(new[] {item.Task,item.Summary,item.Evidence,item.Conditions,item.Caveat,item.SourceTitle}
                      .All(s => !String.IsNullOrWhiteSpace(s)) &&
                      Uri.TryCreate(item.SourceUrl, UriKind.Absolute, out source) && source.Scheme == "https" && source.Host == "doi.org",
                      "Missing evidence or explanation for " + item.Task);
                Check((item.Values.Length == 0 && item.Metric.Length == 0) ||
                      (item.Values.Length == item.Families.Length && item.Metric.Length > 0
                       && item.Values.All(v => v >= 0 && !Double.IsNaN(v) && !Double.IsInfinity(v)) && item.Values.Max() > 0),
                      "Invalid chart data for " + item.Task);
                Check(item.ReferenceValue.HasValue == !String.IsNullOrWhiteSpace(item.ReferenceLabel) &&
                      (!item.ReferenceValue.HasValue || item.Values.Length > 0 && item.ReferenceValue >= 0) &&
                      (!item.ScaleMaximum.HasValue || item.Values.Length > 0 && item.ScaleMaximum >= item.Values.Max()
                        && item.ScaleMaximum >= item.ReferenceValue.GetValueOrDefault()), "Invalid chart scale or control for " + item.Task);
            }
        }
        Console.WriteLine("Guide: {0} tasks, {1} measured comparisons.", allCases.Length, allCases.Count(c => c.Values.Length > 0));
        Console.WriteLine("Catalog: {0} families, shortlists {1}/{2}/{3}, {4} guides and legacy acoustic filtering passed.",
                          all.Length, mechanics.Length, biomaterials.Length, acoustics.Length, guides.Count);
    }
}
