using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    public sealed class SingleBodyFitReport
    {
        public double TargetPercent { get; internal set; }
        public bool WithinTolerance { get; internal set; }
        public int Trials { get; internal set; }
        public int BodiesBefore { get; internal set; }
        public double? NearestBelowPercent { get; internal set; }
        public double? NearestAbovePercent { get; internal set; }
    }

    public static partial class Porosity
    {
        public static PorosityResult BuildSingleBody(Spec spec, Plate plate, double targetPercent, CancellationToken token)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            token.ThrowIfCancellationRequested();
            ValidateTarget(targetPercent);
            // The saved wall can be the previous fit. Reopening must explore the same thicknesses.
            var trial = spec.WithThickness(Geometry.MinimumWallMm);
            Geometry.Validate(trial);
            return new SingleBodySearch(trial,plate,targetPercent,token).Run();
        }

        sealed class SingleBodySearch
        {
            const int MaxTrials = 32;
            const double FitPrecision = .000001; // Percentage points, on a smooth branch.
            readonly Spec trial;
            readonly Plate plate;
            readonly double target, region;
            readonly CancellationToken token;
            readonly SingleBodyFitReport report = new SingleBodyFitReport();
            readonly SortedList<double,double?> samples = new SortedList<double,double?>();
            PorosityResult best;
            string validationError;

            internal SingleBodySearch(Spec trial, Plate plate, double target, CancellationToken token)
            {
                this.trial = trial;
                this.plate = plate;
                this.target = target;
                this.token = token;
                region = RegionVolumeMm3(trial,plate);
                report.TargetPercent = target;
            }

            internal PorosityResult Run()
            {
                double thin = Geometry.MinimumWallMm, thick = trial.Period * Geometry.MaximumWallFraction;
                for (int i = 0; i <= 4; i++)
                {
                    Probe(i == 4 ? thick : thin + (thick-thin)*(i/4.0));
                    if (Reached()) break;
                }
                double wall;
                while (!Reached() && samples.Count < MaxTrials && NextWall(out wall)) Probe(wall);
                token.ThrowIfCancellationRequested();
                if (best == null)
                    throw new ArgumentException("Среди проверенных толщин не удалось построить одно замкнутое тело. " +
                        (validationError ?? "Измените область, период или детализацию."));
                report.WithinTolerance = Math.Abs(best.Percent-target) <= TolerancePercent;
                return best;
            }

            bool Reached() { return best != null && Math.Abs(best.Percent-target) <= FitPrecision; }

            void Probe(double wall)
            {
                token.ThrowIfCancellationRequested();
                trial.Thickness = wall;
                bool exportable;
                var mesh = Geometry.BuildCore(trial,plate,token,true,out exportable);
                report.Trials++;
                // An empty sheet can guide the search away from this wall but cannot be exported.
                if (mesh.Indices.Length == 0) { samples.Add(wall,100); return; }
                if (!exportable) { samples.Add(wall,null); return; }
                try
                {
                    double[] volumes;
                    int[] labels = MorphBodies.RankMaterialBodies(mesh,token,out volumes);
                    double percent = VoidPercent(volumes[0],region);
                    samples.Add(wall,percent);
                    if (percent < target && report.NearestBelowPercent.HasValue && percent < report.NearestBelowPercent.Value-FitPrecision) return;
                    if (percent > target && report.NearestAbovePercent.HasValue && percent > report.NearestAbovePercent.Value+FitPrecision) return;

                    int before = volumes.Length;
                    if (labels != null) mesh = MorphBodies.CopyFaces(mesh,labels,group => group == 1,token);
                    // Validate the actual surviving solid at STL precision, including box and planar hosts.
                    mesh.PendingSolidCheck = true;
                    bool repaired = Geometry.PrepareSolidOutput(mesh,token);
                    if (repaired)
                    {
                        MorphBodies.RankMaterialBodies(mesh,token,out volumes);
                        if (volumes.Length != 1) throw new ArgumentException("Исправленная STL-сетка содержит несколько тел.");
                    }
                    double material = MeshVolumeMm3(mesh,token);
                    percent = VoidPercent(material,region);
                    samples[wall] = percent;
                    if (percent <= target && (!report.NearestBelowPercent.HasValue || percent > report.NearestBelowPercent))
                        report.NearestBelowPercent = percent;
                    if (percent >= target && (!report.NearestAbovePercent.HasValue || percent < report.NearestAbovePercent))
                        report.NearestAbovePercent = percent;
                    if (best == null || Math.Abs(percent-target) < Math.Abs(best.Percent-target))
                    {
                        report.BodiesBefore = before;
                        best = new PorosityResult(mesh,wall,material/1000,percent,null,report);
                    }
                }
                catch (ArgumentException error)
                {
                    // A float32 contact or unassignable cavity may occur at just one trial thickness.
                    // Never publish its volume as a verified bound or let it discard usable neighbours.
                    samples[wall] = null;
                    validationError = error.Message;
                }
            }

            bool NextWall(out double wall)
            {
                wall = 0;
                double widest = 0;
                var keys = samples.Keys;
                var values = samples.Values;
                for (int i=0; i+1<keys.Count; i++)
                {
                    double width = keys[i+1]-keys[i];
                    if (width <= widest || width < trial.Period * 1e-8) continue;
                    // The largest component grows with the nested thickening sheets but can
                    // jump at a merger. Skip failed thicknesses when locating a crossing;
                    // explore BOTH sides of the failure, never interpolate its volume.
                    int left = i, right = i+1;
                    while (left >= 0 && !values[left].HasValue) left--;
                    while (right < keys.Count && !values[right].HasValue) right++;
                    double upper = left >= 0 ? values[left].Value : 100;
                    double lower = right < keys.Count ? values[right].Value : 0;
                    if (target < Math.Min(upper,lower) || target > Math.Max(upper,lower)) continue;
                    double fraction = .5;
                    if (left == i && right == i+1 && upper != lower)
                    {
                        fraction = (upper-target)/(upper-lower);
                        // Fast secant steps on a regular branch; bisect on apparent plateaus.
                        if (fraction < .0001 || fraction > .9999) fraction = .5;
                    }
                    wall = keys[i]+width*fraction;
                    widest = width;
                }
                return widest > 0;
            }
        }
    }
}
