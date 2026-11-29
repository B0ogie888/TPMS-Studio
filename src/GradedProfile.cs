using System;

namespace TpmsStudio
{
    public enum GradingAxis { X, Y, Z }

    public sealed class GradedProfile
    {
        public GradingAxis Axis;
        public double Center1, Center2, Width1, Width2;
        public double Target1, Target2, Target3;
        double target4, center3, width3;
        int zoneCount = 3;

        public int ZoneCount { get { return zoneCount; } }

        // Return snapshots. The original public fields remain writable for three-zone clients.
        public double[] Targets
        {
            get
            {
                if (zoneCount == 2) return new[] { Target1, Target2 };
                if (zoneCount == 3) return new[] { Target1, Target2, Target3 };
                return new[] { Target1, Target2, Target3, target4 };
            }
        }
        public double[] Centers
        {
            get
            {
                if (zoneCount == 2) return new[] { Center1 };
                if (zoneCount == 3) return new[] { Center1, Center2 };
                return new[] { Center1, Center2, center3 };
            }
        }
        public double[] Widths
        {
            get
            {
                if (zoneCount == 2) return new[] { Width1 };
                if (zoneCount == 3) return new[] { Width1, Width2 };
                return new[] { Width1, Width2, width3 };
            }
        }

        public static GradedProfile FromZones(GradingAxis axis, double[] targets, double[] centers, double[] widths)
        {
            if (targets == null || targets.Length < 2 || targets.Length > 4 ||
                centers == null || centers.Length != targets.Length - 1 || widths == null || widths.Length != centers.Length)
                throw new ArgumentException("Выберите от двух до четырёх зон и задайте центр и ширину каждого перехода.");
            var profile = new GradedProfile {
                Axis = axis, zoneCount = targets.Length, Target1 = targets[0], Target2 = targets[1],
                Center1 = centers[0], Width1 = widths[0]
            };
            if (targets.Length >= 3)
            {
                profile.Target3 = targets[2]; profile.Center2 = centers[1]; profile.Width2 = widths[1];
            }
            if (targets.Length == 4)
            {
                profile.target4 = targets[3]; profile.center3 = centers[2]; profile.width3 = widths[2];
            }
            return profile;
        }

        internal static double Coordinate(V3 p, GradingAxis axis)
        {
            return axis == GradingAxis.X ? p.X : axis == GradingAxis.Y ? p.Y : p.Z;
        }

        internal GradedProfile Snapshot() { return (GradedProfile)MemberwiseClone(); }

        internal double[] Limits(Spec spec)
        {
            double minimum = Coordinate(new V3(spec.XMin, spec.YMin, spec.ZMin), Axis);
            double maximum = Coordinate(new V3(spec.XMax, spec.YMax, spec.ZMax), Axis);
            double[] centers = Centers, widths = Widths;
            var limits = new double[2 * zoneCount];
            limits[0] = minimum;
            limits[limits.Length - 1] = maximum;
            for (int i = 0; i < centers.Length; i++)
            {
                limits[2*i+1] = centers[i] - widths[i] / 2;
                limits[2*i+2] = centers[i] + widths[i] / 2;
            }
            return limits;
        }

        // Resolution is a build constraint. A valid but under-resolved draft can still be saved.
        public void ValidateResolution(Spec spec, Plate plate)
        {
            ValidateResolution(spec, plate, Targets);
        }

        internal void ValidateResolution(Spec spec, Plate plate, double[] values)
        {
            double[] limits = Limits(spec);
            double span = limits[limits.Length - 1] - limits[0];
            bool planarEstimate = plate != null && !plate.IsSolid && Axis != GradingAxis.Z;
            double step = planarEstimate ? spec.Period / spec.Samples :
                span / Math.Max(1, Math.Ceiling(span * spec.Samples / spec.Period));
            double minimum = 2 * step;
            double[] widths = Widths;
            for (int i = 0; i < widths.Length; i++)
                if (values[i] != values[i+1]) RequireResolved(i+1, widths[i], minimum, planarEstimate);
        }

        static void RequireResolved(int transition, double width, double minimum, bool planarEstimate)
        {
            if (width >= minimum * (1 - 1e-12)) return;
            string grid = planarEstimate ? "по номинальному шагу сетки пластины" : "по шагу сетки вдоль выбранной оси";
            throw new ArgumentException(String.Format(System.Globalization.CultureInfo.GetCultureInfo("ru-RU"),
                "Переход {0} имеет ширину {1:G7} мм. Для плавного изменения стенки нужны минимум два шага, {2:G7} мм {3}. Увеличьте ширину или детализацию.",
                transition, width, minimum, grid));
        }

        public void Validate(Spec spec)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (!Enum.IsDefined(typeof(SurfaceKind), spec.Kind))
                throw new ArgumentException("Выберите семейство структуры для зон пористости.");
            if (!Enum.IsDefined(typeof(GradingAxis), Axis))
                throw new ArgumentException("Выберите ось градации X, Y или Z.");
            foreach (double target in Targets) Porosity.ValidateTarget(target);
            foreach (double width in Widths)
                if (!(width > 0)) throw new ArgumentException("Ширина каждой переходной полосы должна быть положительной.");
            double[] limits = Limits(spec);
            for (int i = 1; i < limits.Length; i++)
                if (!(limits[i] > limits[i-1]))
                    throw new ArgumentException("Полосы перехода должны идти по порядку внутри детали и оставлять у каждой зоны плато положительной длины.");
        }
    }

    public sealed class GradedReport
    {
        public double[] ThicknessMm { get; internal set; }
        public double[] PlateauPercent { get; internal set; }
        public double[] PlateauVolumeMm3 { get; internal set; }
        public double[] PlateauMaterialMm3 { get; internal set; }
        public double[] ProfilePositionMm { get; internal set; }
        public double[] ProfilePercent { get; internal set; }
    }

    // A smoothstep in target porosity, followed by the monotone inverse calibration
    // curve fitted at the two endpoints and midpoint of each transition.
    internal sealed class GradedWall
    {
        readonly GradingAxis axis;
        readonly double[] limits, wall, curvature;

        internal GradedWall(GradingAxis axis, double[] limits, double[] wall, double[] curvature)
        {
            this.axis = axis;
            this.limits = limits;
            this.wall = wall;
            this.curvature = curvature;
        }

        internal double At(V3 p)
        {
            return AtCoordinate(GradedProfile.Coordinate(p, axis));
        }

        internal double AtCoordinate(double u)
        {
            for (int i = 0; i < wall.Length - 1; i++)
            {
                if (u <= limits[2*i+1]) return wall[i];
                if (u < limits[2*i+2]) return Transition(u, i);
            }
            return wall[wall.Length-1];
        }

        double Transition(double u, int zone)
        {
            int i = 2 * zone + 1;
            double t = (u - limits[i]) / (limits[i+1] - limits[i]);
            t = t*t*(3 - 2*t);
            double weight = t + curvature[zone]*t*(1-t);
            return wall[zone] + weight*(wall[zone+1] - wall[zone]);
        }
    }
}
