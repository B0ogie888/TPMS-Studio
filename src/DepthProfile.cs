using System;
using System.Collections.Generic;
using System.Globalization;

namespace TpmsStudio
{
    public sealed class DepthProfile
    {
        public int[] FaceIndices;
        public double[] Targets, Centers, Widths;

        internal DepthProfile Snapshot()
        {
            return new DepthProfile { FaceIndices = (int[])FaceIndices.Clone(), Targets = (double[])Targets.Clone(),
                                      Centers = (double[])Centers.Clone(), Widths = (double[])Widths.Clone() };
        }

        internal void ValidateDefinition(Spec spec, int faceCount)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (!Enum.IsDefined(typeof(SurfaceKind), spec.Kind))
                throw new ArgumentException("Выберите семейство структуры для слоёв по глубине.");
            if (FaceIndices == null || FaceIndices.Length == 0 || FaceIndices.Length > faceCount)
                throw new ArgumentException("Выберите хотя бы одну грань на исходном STL.");
            var selected = new HashSet<int>();
            foreach (int face in FaceIndices)
                if ((uint)face >= faceCount || !selected.Add(face))
                    throw new ArgumentException("В выбранном участке есть повтор или индекс грани вне исходного STL.");
            if (Targets == null || Targets.Length < 2 || Targets.Length > 4 || Centers == null || Widths == null ||
                Centers.Length != Targets.Length - 1 || Widths.Length != Centers.Length)
                throw new ArgumentException(
                    "Нужны от двух до четырёх целей и по одному переходу между соседними зонами.");
            foreach (double target in Targets) Porosity.ValidateTarget(target);
            double end = 0;
            for (int i = 0; i < Widths.Length; i++)
            {
                double left = Centers[i] - Widths[i] / 2, right = Centers[i] + Widths[i] / 2;
                if (!(Widths[i] > 0 && left > end && right > left) || double.IsInfinity(right))
                    throw new ArgumentException("Глубины переходов должны возрастать от 0 мм, полосы должны " +
                                                "оставлять положительную ширину каждого плато.");
                end = right;
            }
        }

        public void Validate(Spec spec, Plate plate)
        {
            if (plate == null) throw new ArgumentException("Для зон по глубине импортируйте исходное STL-тело.");
            ValidateDefinition(spec, plate.FaceCount);
        }

        public void ValidateResolution(Spec spec, Plate plate)
        {
            Validate(spec, plate);
            ValidateResolution(spec, Targets);
        }

        internal void ValidateResolution(Spec spec, double[] walls)
        {
            double minimum = 2 * spec.Period / spec.Samples;
            for (int i = 0; i < Widths.Length; i++)
                if (walls[i] != walls[i + 1] && Widths[i] < minimum * (1 - 1e-12))
                    throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                                                              "Переход {0} по глубине уже двух номинальных шагов " +
                                                              "сетки ({1:G6} мм). Увеличьте ширину или детализацию.",
                                                              i + 1, minimum));
        }

        internal double[] Limits()
        {
            var limits = new double[2 * Targets.Length];
            for (int i = 0; i < Centers.Length; i++)
            {
                limits[2 * i + 1] = Centers[i] - Widths[i] / 2;
                limits[2 * i + 2] = Centers[i] + Widths[i] / 2;
            }
            limits[limits.Length - 1] = double.PositiveInfinity;
            return limits;
        }
    }

    public sealed class DepthResult
    {
        public MeshData Mesh { get; internal set; }
        public DepthSurface Surface { get; internal set; }
        public double MaterialCm3 { get; internal set; }
        public double Percent { get; internal set; }
        // Maximum witnessed at source vertices or at sampled points in occupied intervals.
        public double MaximumDepthMm { get; internal set; }
        public double[] ThicknessMm { get; internal set; }
        public double[] PlateauPercent { get; internal set; }
        public double[] PlateauVolumeMm3 { get; internal set; }
        public double[] PlateauMaterialMm3 { get; internal set; }
        // Largest observed difference to the coarser grid and the four offset subgrids, in percentage points.
        public double[] PlateauErrorPercent { get; internal set; }
        public double[] PlateauVolumeErrorMm3 { get; internal set; }
        public double[] PlateauMaterialErrorMm3 { get; internal set; }
        public double[] ProfilePositionMm { get; internal set; }
        public double[] ProfilePercent { get; internal set; }
        public double ProfileBinWidthMm { get; internal set; }
    }

    // A build keeps the same source-domain tessellation across all calibration trials.
    // Reuse its nodal distances, including the inserted nodes on a clipped STL boundary.
    internal sealed class DepthNodeMap
    {
        internal readonly DepthSurface Surface;
        double[] plusOne = new double[256];
        internal DepthNodeMap(DepthSurface surface) { Surface = surface; }

        internal double At(int id, V3 p)
        {
            if (id >= plusOne.Length) Array.Resize(ref plusOne, Math.Max(id + 1, plusOne.Length * 2));
            if (plusOne[id] == 0) plusOne[id] = Surface.Distance(p) + 1;
            return plusOne[id] - 1;
        }
    }

    internal sealed class DepthWall
    {
        readonly DepthNodeMap nodes;
        readonly GradedWall curve;
        internal DepthWall(DepthNodeMap nodes, double[] limits, double[] walls, double[] curvature)
        {
            this.nodes = nodes;
            curve = new GradedWall(GradingAxis.X, limits, walls, curvature);
        }
        internal double At(int id, V3 p) { return curve.AtCoordinate(nodes.At(id, p)); }
    }
}
