using System;
using System.Globalization;
using System.Threading;

namespace TpmsStudio
{
    public sealed class PorosityResult
    {
        public MeshData Mesh { get; private set; }
        public double ThicknessMm { get; private set; }
        public double MaterialCm3 { get; private set; }
        public double Percent { get; private set; }
        public GradedReport Grading { get; private set; }
        public SingleBodyFitReport SingleBody { get; private set; }

        internal PorosityResult(MeshData mesh, double thicknessMm, double materialCm3, double percent,
            GradedReport grading = null, SingleBodyFitReport singleBody = null)
        {
            Mesh = mesh;
            ThicknessMm = thicknessMm;
            MaterialCm3 = materialCm3;
            Percent = percent;
            Grading = grading;
            SingleBody = singleBody;
        }
    }

    public static partial class Porosity
    {
        public const double TolerancePercent = 0.1; // Absolute percentage points.

        public static void ValidateTarget(double percent)
        {
            if (!(percent > 0 && percent < 100))
                throw new ArgumentException("Целевая пористость должна быть больше 0 и меньше 100 %.");
        }

        public static PorosityResult Build(Spec spec, Plate plate, double? targetPercent, CancellationToken token)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            token.ThrowIfCancellationRequested();
            double regionMm3 = RegionVolumeMm3(spec, plate);
            if (!targetPercent.HasValue)
                return Measure(spec, plate, regionMm3, null, token);

            double target = targetPercent.Value;
            ValidateTarget(target);
            double thin = Geometry.MinimumWallMm;
            double thick = spec.Period * Geometry.MaximumWallFraction;
            var trialSpec = spec.WithThickness(thin);
            PorosityResult thinMatch, thickMatch;
            double maxPercent = Probe(trialSpec, thin, plate, regionMm3, target, token, out thinMatch);
            double minPercent = Probe(trialSpec, thick, plate, regionMm3, target, token, out thickMatch);
            if (thinMatch != null) return thinMatch;
            if (thickMatch != null) return thickMatch;
            if (target > maxPercent + 1e-9 || target < minPercent - 1e-9)
            {
                throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                    "Цель {0:G6} % недостижима. Расчётный диапазон для этой области и сетки — от {1:G7} до {2:G7} %.",
                    target, minPercent, maxPercent));
            }

            // A thicker sheet contains the thinner sheet. Interpolate between the
            // two measured bounds, retaining a minimum step when the curve is flat.
            for (int i = 0; i < 50; i++)
            {
                double span = maxPercent - minPercent;
                double fraction = span > 0 ? (maxPercent - target) / span : 0.5;
                fraction = Math.Max(0.25, Math.Min(0.75, fraction));
                double thickness = thin + (thick - thin) * fraction;
                if (thickness <= thin || thickness >= thick) break;
                PorosityResult match;
                double percent = Probe(trialSpec, thickness, plate, regionMm3, target, token, out match);
                if (match != null) return match;

                if (percent >= target) { thin = thickness; maxPercent = percent; }
                else { thick = thickness; minPercent = percent; }
            }
            throw new ArgumentException("Не удалось получить пригодную для STL сетку с точностью 0,1 п.п. Попробуйте другую детализацию или целевую пористость.");
        }

        private static double Probe(Spec trial, double thickness, Plate plate, double regionMm3,
            double target, CancellationToken token, out PorosityResult match)
        {
            trial.Thickness = thickness;
            var measured = Measure(trial, plate, regionMm3, target, token);
            match = measured.Mesh != null && Math.Abs(measured.Percent - target) <= TolerancePercent ? measured : null;
            return measured.Percent;
        }

        private static PorosityResult Measure(Spec spec, Plate plate, double regionMm3,
            double? target, CancellationToken token)
        {
            bool exportable;
            var mesh = Geometry.BuildCore(spec, plate, token, target.HasValue, out exportable);
            double materialMm3 = MeshVolumeMm3(mesh, token);
            double percentage = VoidPercent(materialMm3,regionMm3);
            if (exportable && (!target.HasValue || Math.Abs(percentage-target.Value) <= TolerancePercent) &&
                Geometry.PrepareSolidOutput(mesh,token))
            {
                materialMm3 = MeshVolumeMm3(mesh,token);
                percentage = VoidPercent(materialMm3,regionMm3);
            }
            return new PorosityResult(exportable ? mesh : null, spec.Thickness, materialMm3 / 1000.0, percentage);
        }

        internal static double VoidPercent(double materialMm3, double regionMm3)
        {
            // STL vertices use single precision, while the design bounds use doubles.
            return Math.Max(0.0, Math.Min(100.0, 100 * (1 - materialMm3 / regionMm3)));
        }

        internal static double MeshVolumeMm3(MeshData mesh, CancellationToken token)
        {
            if (mesh.Indices.Length == 0) return 0;
            V3 origin = mesh.Vertices[0];
            double sum = 0;
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                var a = V3.Minus(mesh.Vertices[mesh.Indices[i]], origin);
                var b = V3.Minus(mesh.Vertices[mesh.Indices[i+1]], origin);
                var c = V3.Minus(mesh.Vertices[mesh.Indices[i+2]], origin);
                sum += V3.Dot(a, V3.Cross(b,c));
            }
            return Math.Abs(sum) / 6.0;
        }

        public static double RegionVolumeMm3(Spec s, Plate plate)
        {
            double thickness = s.ZMax - s.ZMin;
            if (plate == null) return (s.XMax-s.XMin) * (s.YMax-s.YMin) * thickness;
            return plate.VolumeMm3;
        }
    }
}
