using System;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    public static class GradedGyroid
    {
        public const double TolerancePercent = GradedStructures.TolerancePercent;

        public static PorosityResult Build(Spec spec, Plate plate, GradedProfile profile, CancellationToken token)
        {
            return GradedStructures.Build(spec, plate, profile, token);
        }
    }

    public static class GradedStructures
    {
        public const double TolerancePercent = 1.0;

        public static PorosityResult Build(Spec spec, Plate plate, GradedProfile profile, CancellationToken token)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (profile == null) throw new ArgumentNullException("profile");
            token.ThrowIfCancellationRequested();
            // A graded run owns its thicknesses. Keep the caller's nominal wall and settings intact.
            spec = spec.WithThickness(Geometry.MinimumWallMm);
            profile = profile.Snapshot();
            Geometry.Validate(spec);
            profile.Validate(spec);
            profile.ValidateResolution(spec, plate);
            GradingAxis axis = profile.Axis;
            double[] limits = profile.Limits(spec);
            double[] targets = profile.Targets;
            int zones = targets.Length;
            var volumes = new GradedVolumes(spec, plate, axis, limits, token);
            if (targets.All(value => value == targets[0]))
            {
                var uniform = Porosity.Build(spec, plate, targets[0], token);
                var walls = Enumerable.Repeat(uniform.ThicknessMm, zones).ToArray();
                return Result(spec, plate, uniform.Mesh, walls, volumes, volumes.Measure(uniform.Mesh, token), token);
            }

            var calibration = new GradedCalibration(spec, token);
            var wall = Array.ConvertAll(targets, calibration.Wall);
            var curvature = new double[zones - 1];
            for (int i = 0; i < curvature.Length; i++)
                curvature[i] = calibration.Curvature(targets[i], targets[i+1]);

            double minimum = Geometry.MinimumWallMm, maximum = Geometry.MaximumWallFraction * spec.Period;
            double[] low = Enumerable.Repeat(minimum, zones).ToArray(), high = Enumerable.Repeat(maximum, zones).ToArray();
            double[] highPercent = null, lowPercent = null, actual = new double[zones];
            for (int iteration = 0; iteration < 24; iteration++)
            {
                token.ThrowIfCancellationRequested();
                bool exportable;
                var varying = new GradedWall(axis, limits, wall, curvature);
                var model = Geometry.BuildCore(spec.WithThickness(wall[0]), plate, token, true, out exportable, varying);
                var material = volumes.Measure(model, token);
                bool within = true;
                for (int i = 0; i < zones; i++)
                {
                    actual[i] = 100 * (1 - material[i] / volumes.Region[i]);
                    if (Math.Abs(actual[i] - targets[i]) > TolerancePercent) within = false;
                }
                if (within && exportable)
                {
                    if (Geometry.PrepareSolidOutput(model,token))
                    {
                        material = volumes.Measure(model,token);
                        for (int i = 0; i < zones; i++)
                            if (Math.Abs(100*(1-material[i]/volumes.Region[i])-targets[i]) > TolerancePercent)
                                throw new ArgumentException("После проверки STL пористость плато вышла за допуск. Измените детализацию.");
                    }
                    // Equal requested porosities on two different crops may need unequal walls.
                    profile.ValidateResolution(spec, plate, wall);
                    return Result(spec, plate, model, wall, volumes, material, token);
                }

                if (iteration == 0)
                {
                    // A cropped feature can contain quite different fractions from a full cell.
                    // Establish the achievable brackets on the actual input and mesh resolution.
                    highPercent = UniformLimits(spec, plate, minimum, volumes, zones, token);
                    lowPercent = UniformLimits(spec, plate, maximum, volumes, zones, token);
                    GradedCalibration.CheckTargetRanges(targets, lowPercent, highPercent, TolerancePercent);
                }
                for (int i = 0; i < zones; i++)
                {
                    double error = actual[i] - targets[i];
                    if (exportable && Math.Abs(error) < .5 * TolerancePercent) continue;
                    if (error >= 0) { low[i] = wall[i]; highPercent[i] = actual[i]; }
                    else { high[i] = wall[i]; lowPercent[i] = actual[i]; }
                    double span = highPercent[i] - lowPercent[i];
                    double t = span > 1e-12 ? (highPercent[i] - targets[i]) / span : .5;
                    if (targets[i] >= highPercent[i] && low[i] == minimum) t = 0;
                    else if (targets[i] <= lowPercent[i] && high[i] == maximum) t = 1;
                    else t = Math.Max(.1, Math.Min(.9, t));
                    wall[i] = low[i] + t * (high[i] - low[i]);
                }
            }
            string[] measured = Array.ConvertAll(actual, value => value.ToString("G5", CultureInfo.GetCultureInfo("ru-RU")));
            throw new ArgumentException("Не удалось получить экспортируемую сетку с допуском 1 п.п. на всех плато. Измерено " +
                String.Join(" / ", measured) + " %. Увеличьте разрешение или длину плато.");
        }

        static double[] UniformLimits(Spec spec, Plate plate, double thickness, GradedVolumes volumes, int zones, CancellationToken token)
        {
            bool exportable;
            var mesh = Geometry.BuildCore(spec.WithThickness(thickness), plate, token, true, out exportable);
            double[] material = volumes.Measure(mesh, token);
            var result = new double[zones];
            for (int i = 0; i < zones; i++) result[i] = 100 * (1 - material[i] / volumes.Region[i]);
            return result;
        }

        static PorosityResult Result(Spec spec, Plate plate, MeshData mesh, double[] walls,
            GradedVolumes volumes, double[] material, CancellationToken token)
        {
            var report = new GradedReport {
                ThicknessMm = (double[])walls.Clone(),
                PlateauPercent = new double[walls.Length],
                PlateauVolumeMm3 = new double[walls.Length],
                PlateauMaterialMm3 = new double[walls.Length],
                ProfilePositionMm = volumes.Positions,
                ProfilePercent = new double[volumes.Positions.Length]
            };
            for (int i = 0; i < walls.Length; i++)
            {
                report.PlateauVolumeMm3[i] = volumes.Region[i];
                report.PlateauMaterialMm3[i] = material[i];
                report.PlateauPercent[i] = 100 * (1 - material[i] / volumes.Region[i]);
            }
            for (int i = 0; i < report.ProfilePercent.Length; i++)
            {
                int window = i + walls.Length;
                double denominator = volumes.Region[window];
                report.ProfilePercent[i] = denominator > 0 ? 100 * (1 - material[window] / denominator) : double.NaN;
            }
            double total = Porosity.MeshVolumeMm3(mesh, token);
            double percent = 100 * (1 - total / Porosity.RegionVolumeMm3(spec, plate));
            return new PorosityResult(mesh, double.NaN, total/1000, Math.Max(0, Math.Min(100, percent)), report);
        }
    }
}
