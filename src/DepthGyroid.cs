using System;
using System.Globalization;
using System.Threading;

namespace TpmsStudio
{
    public static class DepthGyroid
    {
        public const double TolerancePercent = DepthStructures.TolerancePercent;
        public const double MeasurementTolerancePercent = DepthStructures.MeasurementTolerancePercent;

        public static DepthResult Build(Spec spec, Plate plate, DepthProfile profile, CancellationToken token)
        {
            return DepthStructures.Build(spec, plate, profile, token);
        }
    }

    public static class DepthStructures
    {
        public const double TolerancePercent = 1;
        public const double MeasurementTolerancePercent = .7;
        const int BaseRayBudget = 4096, MaxRayBudget = 262144;

        public static DepthResult Build(Spec spec, Plate plate, DepthProfile profile, CancellationToken token)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (profile == null) throw new ArgumentNullException("profile");
            token.ThrowIfCancellationRequested();
            spec = spec.WithThickness(Geometry.MinimumWallMm);
            Geometry.Validate(spec);
            profile.Validate(spec, plate);
            profile = profile.Snapshot();
            profile.ValidateResolution(spec, profile.Targets);
            if (spec.XMin != plate.XMin || spec.XMax != plate.XMax || spec.YMin != plate.YMin ||
                spec.YMax != plate.YMax || spec.ZMin != plate.ZMin || spec.ZMax != plate.ZMax)
                throw new ArgumentException("Габариты расчёта по глубине должны совпадать с исходным STL.");
            return new Fit(spec, plate, profile, token).Run();
        }

        sealed class Fit
        {
            readonly Spec spec;
            readonly Plate plate;
            readonly DepthProfile profile;
            readonly CancellationToken token;
            readonly MeshData original;
            readonly DepthNodeMap map;
            readonly int axis, zones;
            readonly double[] limits, curvature, walls;
            readonly bool uniform;
            readonly double wallMin, wallMax;
            MeshData uniformMesh;

            internal Fit(Spec spec, Plate plate, DepthProfile profile, CancellationToken token)
            {
                this.spec = spec;
                this.plate = plate;
                this.profile = profile;
                this.token = token;
                original = plate.BoundaryMesh;
                map = new DepthNodeMap(DepthSurface.Create(plate, profile.FaceIndices, token));
                axis = DepthRays.ChooseAxis(original, profile.FaceIndices);
                limits = profile.Limits();
                zones = profile.Targets.Length;
                wallMin = Geometry.MinimumWallMm;
                wallMax = Geometry.MaximumWallFraction * spec.Period;
                uniform = Array.TrueForAll(profile.Targets, x => x == profile.Targets[0]);
                curvature = new double[zones - 1];
                walls = new double[zones];
                if (uniform)
                {
                    var model = Porosity.Build(spec, plate, profile.Targets[0], token);
                    uniformMesh = model.Mesh;
                    for (int i = 0; i < zones; i++) walls[i] = model.ThicknessMm;
                }
                else
                {
                    var calibration = new GradedCalibration(spec, token);
                    for (int i = 0; i < zones; i++) walls[i] = calibration.Wall(profile.Targets[i]);
                    for (int i = 0; i < curvature.Length; i++)
                        curvature[i] = calibration.Curvature(profile.Targets[i], profile.Targets[i + 1]);
                }
            }

            internal DepthResult Run()
            {
                var size = new V3(spec.XMax - spec.XMin, spec.YMax - spec.YMin, spec.ZMax - spec.ZMin);
                double baseStep = spec.Period / Math.Max(16, Math.Min(32, spec.Samples));
                double u = DepthRays.Component(size, (axis + 1) % 3) / baseStep;
                double v = DepthRays.Component(size, (axis + 2) % 3) / baseStep;
                double scale = Math.Min(1, Math.Sqrt(BaseRayBudget / (Math.Max(4, u) * Math.Max(4, v))));
                int nu = Math.Max(4, 2 * (int)Math.Ceiling(u * scale / 2)),
                    nv = Math.Max(4, 2 * (int)Math.Ceiling(v * scale / 2));
                while ((long)nu * nv > BaseRayBudget)
                {
                    if (nu >= nv)
                        nu -= 2;
                    else
                        nv -= 2;
                }
                var rays = new DepthRays(spec, axis, nu, nv);
                var hits = rays.Intersections(original, token);
                double maximum = DepthQuadrature.EstimateMaximum(rays, hits, original, map.Surface, spec.Period, token);
                if (!(maximum > 0))
                    throw new ArgumentException("Не удалось измерить положительную глубину внутри исходной оболочки.");
                var bins = new DepthBins(limits, maximum, spec.Period);
                var coarse = new DepthQuadrature(rays, hits, map.Surface, bins, baseStep, maximum, token);
                string convergenceProblem = null;
                for (int refinement = 1; refinement <= 4; refinement++)
                {
                    nu *= 2;
                    nv *= 2;
                    if ((long)nu * nv > MaxRayBudget) break;
                    rays = new DepthRays(spec, axis, nu, nv);
                    hits = rays.Intersections(original, token);
                    var fine = new DepthQuadrature(rays, hits, map.Surface, bins, baseStep / (1 << refinement),
                                                   coarse.Maximum, token);
                    if (fine.Maximum <= limits[limits.Length - 2])
                    {
                        if (refinement == 1)
                        {
                            coarse = fine;
                            continue;
                        }
                        throw new ArgumentException(
                            String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                                          "Последнее плато начинается на {0:G6} мм. Наибольшая измеренная глубина " +
                                          "внутри STL — {1:G6} мм. Уменьшите глубину перехода.",
                                          limits[limits.Length - 2], fine.Maximum));
                    }
                    bool absent = false;
                    for (int i = 0; i < zones; i++)
                        if (fine.Region.Zones[i] <= plate.VolumeMm3 * 1e-12) absent = true;
                    if (absent)
                    {
                        if (refinement == 1)
                        {
                            coarse = fine;
                            continue;
                        }
                        throw new ArgumentException("В одном из плато глубины не обнаружен объём исходного тела. " +
                                                    "Измените глубины или выбранные грани.");
                    }

                    MeshData mesh;
                    DepthTotals fineMaterial;
                    Calibrate(fine, out mesh, out fineMaterial);
                    if (Geometry.PrepareSolidOutput(mesh,token)) fineMaterial = fine.Measure(mesh);
                    var coarseMaterial = coarse.Measure(mesh);
                    var result = Result(mesh, bins, fine, fineMaterial, coarse, coarseMaterial);
                    convergenceProblem = ConvergenceProblem(result, fine.Region.AllIntervals, fineMaterial.AllIntervals);
                    if (convergenceProblem == null)
                    {
                        profile.ValidateResolution(spec, walls);
                        return result;
                    }
                    coarse = fine;
                }
                throw new ArgumentException(convergenceProblem == null
                    ? "Плато по глубине не разрешены внутри исходного STL. Уменьшите глубины переходов или выберите другой участок."
                    : convergenceProblem + " Увеличьте измеряемый слой или измените выбор граней.");
            }

            string ConvergenceProblem(DepthResult result, double sampledRegion, double sampledMaterial)
            {
                var culture = CultureInfo.GetCultureInfo("ru-RU");
                for (int i = 0; i < zones; i++)
                {
                    double uncertainty = result.PlateauErrorPercent[i];
                    if (uncertainty > MeasurementTolerancePercent ||
                        (!uniform && Math.Abs(result.PlateauPercent[i] - profile.Targets[i]) + uncertainty > TolerancePercent))
                        return String.Format(culture, "Для плато {0} получено {1:F2} % пористости, расхождение сеток {2:F2} п.п.",
                                             i + 1, result.PlateauPercent[i], uncertainty);
                    double volumeFraction = result.PlateauVolumeErrorMm3[i] / result.PlateauVolumeMm3[i];
                    if (volumeFraction > .025)
                        return String.Format(culture, "При измерении исходного объёма плато {0} сетки разошлись на {1:F2} % при допуске 2,5 %.",
                                             i + 1, 100 * volumeFraction);
                }
                double totalMaterial = result.MaterialCm3 * 1000;
                if (Math.Abs(sampledRegion - plate.VolumeMm3) > .01 * plate.VolumeMm3 ||
                    Math.Abs(sampledMaterial - totalMaterial) > .01 * totalMaterial)
                    return "Измерение лучами расходится с полным объёмом исходного тела или готовой сетки более чем на 1 %.";
                return null;
            }

            void Calibrate(DepthQuadrature sample, out MeshData mesh, out DepthTotals measured)
            {
                if (uniform)
                {
                    mesh = uniformMesh;
                    measured = sample.Measure(mesh);
                    return;
                }
                var low = new double[zones];
                var high = new double[zones];
                var percentLow = new double[zones];
                var percentHigh = new double[zones];
                for (int i = 0; i < zones; i++)
                {
                    low[i] = wallMin;
                    high[i] = wallMax;
                    percentLow[i] = 100;
                    percentHigh[i] = 0;
                }
                double[] actual = new double[zones];
                for (int iteration = 0; iteration < 20; iteration++)
                {
                    bool exportable;
                    var wall = new DepthWall(map, limits, walls, curvature);
                    mesh = Geometry.BuildCore(spec.WithThickness(walls[0]), plate, token, true, out exportable, null,
                                              null, wall);
                    measured = sample.Measure(mesh);
                    bool acceptable = exportable;
                    for (int i = 0; i < zones; i++)
                    {
                        actual[i] = 100 * (1 - measured.Zones[i] / sample.Region.Zones[i]);
                        if (Math.Abs(actual[i] - profile.Targets[i]) > .20) acceptable = false;
                    }
                    if (acceptable) return;
                    bool moved = false;
                    for (int i = 0; i < zones; i++)
                    {
                        double error = actual[i] - profile.Targets[i];
                        if (exportable && Math.Abs(error) <= .15) continue;
                        if (error >= 0)
                        {
                            low[i] = walls[i];
                            percentLow[i] = actual[i];
                        }
                        else
                        {
                            high[i] = walls[i];
                            percentHigh[i] = actual[i];
                        }
                        double span = percentLow[i] - percentHigh[i];
                        double t = span > 1e-10 ? (percentLow[i] - profile.Targets[i]) / span : .5;
                        t = Math.Max(.08, Math.Min(.92, t));
                        double next = low[i] + t * (high[i] - low[i]);
                        if (Math.Abs(next - walls[i]) > spec.Period * 1e-9) moved = true;
                        walls[i] = next;
                    }
                    if (!moved) break;
                }
                // The ray integrals include the selected surface, the cropped host and this grid.
                // Only build the endpoint meshes when a fit fails.
                double[] minima = EndpointPercent(sample, wallMax);
                double[] maxima = EndpointPercent(sample, wallMin);
                GradedCalibration.CheckTargetRanges(profile.Targets, minima, maxima, TolerancePercent);
                string[] percents =
                    Array.ConvertAll(actual, x => x.ToString("F2", CultureInfo.GetCultureInfo("ru-RU")));
                throw new ArgumentException(
                    "Не удалось получить экспортируемую сетку с заданными пористостями по глубине. Измерено " +
                    String.Join(" / ", percents) + " %. Проверьте цели, толщину плато и детализацию.");
            }

            double[] EndpointPercent(DepthQuadrature sample, double thickness)
            {
                bool exportable;
                var mesh = Geometry.BuildCore(spec.WithThickness(thickness), plate, token, true, out exportable);
                var measured = sample.Measure(mesh);
                var percent = new double[zones];
                for (int i = 0; i < zones; i++)
                    percent[i] = 100 * (1 - measured.Zones[i] / sample.Region.Zones[i]);
                return percent;
            }

            DepthResult Result(MeshData mesh, DepthBins bins, DepthQuadrature fine, DepthTotals fm,
                               DepthQuadrature coarse, DepthTotals cm)
            {
                double total = Porosity.MeshVolumeMm3(mesh, token);
                var result = new DepthResult { Mesh = mesh,
                                               Surface = map.Surface,
                                               MaterialCm3 = total / 1000,
                                               Percent = 100 * (1 - total / plate.VolumeMm3),
                                               MaximumDepthMm = fine.Maximum,
                                               ThicknessMm = (double[])walls.Clone(),
                                               PlateauPercent = new double[zones],
                                               PlateauVolumeMm3 = (double[])fine.Region.Zones.Clone(),
                                               PlateauMaterialMm3 = (double[])fm.Zones.Clone(),
                                               PlateauErrorPercent = new double[zones],
                                               PlateauVolumeErrorMm3 = new double[zones],
                                               PlateauMaterialErrorMm3 = new double[zones],
                                               ProfilePositionMm = new double[bins.ChartCount],
                                               ProfilePercent = new double[bins.ChartCount],
                                               ProfileBinWidthMm = bins.ChartWidth };
                for (int i = 0; i < zones; i++)
                {
                    double r = fine.Region.Zones[i], m = fm.Zones[i], percent = 100 * (1 - m / r);
                    result.PlateauPercent[i] = percent;
                    double error = coarse.Region.Zones[i] > 0
                                       ? Math.Abs(percent - 100 * (1 - cm.Zones[i] / coarse.Region.Zones[i]))
                                       : double.PositiveInfinity;
                    double volumeError = Math.Abs(r - coarse.Region.Zones[i]),
                           materialError = Math.Abs(m - cm.Zones[i]);
                    // Four interleaved subgrids sample the same footprint at distinct offsets.
                    for (int j = 0; j < 4; j++)
                    {
                        double rj = 4 * fine.Region.Subgrid[i, j], mj = 4 * fm.Subgrid[i, j];
                        error =
                            Math.Max(error, rj > 0 ? Math.Abs(percent - 100 * (1 - mj / rj)) : double.PositiveInfinity);
                        volumeError = Math.Max(volumeError, Math.Abs(r - rj));
                        materialError = Math.Max(materialError, Math.Abs(m - mj));
                    }
                    result.PlateauErrorPercent[i] = error;
                    result.PlateauVolumeErrorMm3[i] = volumeError;
                    result.PlateauMaterialErrorMm3[i] = materialError;
                }
                for (int i = 0; i < bins.ChartCount; i++)
                {
                    double lo = i * bins.ChartWidth;
                    double hi = i == bins.ChartCount - 1 ? fine.Maximum : Math.Min(fine.Maximum, lo + bins.ChartWidth);
                    result.ProfilePositionMm[i] = (lo + hi) / 2;
                    result.ProfilePercent[i] = fine.Region.Histogram[i] > 0
                                                   ? 100 * (1 - fm.Histogram[i] / fine.Region.Histogram[i])
                                                   : double.NaN;
                }
                return result;
            }
        }
    }
}
