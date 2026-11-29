using System;
using System.Globalization;

namespace TpmsStudio
{
    public sealed class MorphProfile
    {
        public SurfaceKind FromKind = SurfaceKind.Gyroid;
        public SurfaceKind ToKind = SurfaceKind.Diamond;
        public bool ConnectedOnly;
        public bool BridgeBand;
        public GradingAxis Axis;
        public double Center, Width, TargetPercent;
        internal bool UsesLegacyBlend { get { return FromKind == SurfaceKind.Gyroid && ToKind == SurfaceKind.Diamond; } }

        internal MorphProfile Snapshot() { return (MorphProfile)MemberwiseClone(); }

        public void Validate(Spec spec)
        {
            if (spec == null) throw new ArgumentNullException("spec");
            if (!Enum.IsDefined(typeof(SurfaceKind), FromKind) || !Enum.IsDefined(typeof(SurfaceKind), ToKind))
                throw new ArgumentException("Выберите два семейства из каталога.");
            if (FromKind == ToKind) throw new ArgumentException("Начальное и конечное семейства должны различаться.");
            if (spec.Kind != FromKind) throw new ArgumentException("Семейство модели должно совпадать с начальным семейством перехода.");
            if (!Enum.IsDefined(typeof(GradingAxis), Axis)) throw new ArgumentException("Выберите ось перехода.");
            Porosity.ValidateTarget(TargetPercent);
            double low = GradedProfile.Coordinate(new V3(spec.XMin,spec.YMin,spec.ZMin), Axis);
            double high = GradedProfile.Coordinate(new V3(spec.XMax,spec.YMax,spec.ZMax), Axis);
            if (!(Width > 0 && Center - Width/2 > low && Center + Width/2 < high))
                throw new ArgumentException("Переход должен иметь положительную ширину и оставлять внутри детали два ненулевых плато.");
        }

        public void ValidateResolution(Spec spec, Plate plate)
        {
            double lo = GradedProfile.Coordinate(new V3(spec.XMin,spec.YMin,spec.ZMin), Axis);
            double hi = GradedProfile.Coordinate(new V3(spec.XMax,spec.YMax,spec.ZMax), Axis);
            bool planarEstimate = plate != null && !plate.IsSolid && Axis != GradingAxis.Z;
            double spacing = planarEstimate ? spec.Period / spec.Samples :
                (hi-lo) / Math.Max(1, Math.Ceiling((hi-lo)*spec.Samples/spec.Period));
            // Five wall controls, at least two sampled intervals per quarter.
            double required = 8 * spacing;
            if (Width < required * (1-1e-12))
                throw new ArgumentException(String.Format(CultureInfo.GetCultureInfo("ru-RU"),
                    "Для перехода между семействами нужны восемь шагов сетки по оси, минимум {0:G7} мм{1}. Увеличьте ширину или детализацию.",
                    required, planarEstimate ? " по номинальному шагу сетки пластины" : ""));
        }
    }

    public sealed class MorphResult
    {
        public MeshData Mesh { get; internal set; }
        public double Percent { get; internal set; }
        public double MaterialCm3 { get; internal set; }
        public double[] ThicknessMm { get; internal set; }
        public double[] ControlThicknessMm { get; internal set; }
        public double[] PlateauPercent { get; internal set; }
        public double[] PlateauVolumeMm3 { get; internal set; }
        public double[] PlateauMaterialMm3 { get; internal set; }
        public double[] ProfilePositionMm { get; internal set; }
        public double[] ProfilePercent { get; internal set; }
        public double TransitionPercent { get; internal set; }
        public double MaxTransitionWindowError { get; internal set; }
        public double MinimumSampledGradient { get; internal set; }
        public double MinimumGradientPositionMm { get; internal set; }
        public double[] TransitionThirdsPercent { get; internal set; }
        public int ToFieldSign { get; internal set; }
        public int DiamondSign { get { return ToFieldSign; } internal set { ToFieldSign = value; } }
        public int BoundaryComponents { get; internal set; }
        public int BridgingComponents { get; internal set; }
        public int MaterialBodiesBefore { get; internal set; }
        public int MaterialBodiesAfter { get; internal set; }
        public double RemovedVolumeMm3 { get; internal set; }
        public int BandBodiesBefore { get; internal set; }
        public int BandBodiesAfter { get; internal set; }
        public int BandBridgeCount { get; internal set; }
        public double BandAddedVolumeMm3 { get; internal set; }
        /// <summary>Excluded physical bodies from the accepted wall fit, in descending net volume.
        /// Always empty when no body was removed. The retained production geometry is in Mesh.</summary>
        public MorphRemovedBody[] RemovedBodies { get; internal set; }

        public MorphResult() { RemovedBodies = MorphRemovedBody.Empty; }
    }

    /// <summary>One excluded physical body in world millimetres. Mesh contains its exact oriented
    /// triangles, including its cavities. An island inside a cavity has its own entry. VolumeMm3
    /// is net material volume. Minimum and Maximum enclose its vertices. Id starts at one and
    /// denotes a rank within this result. Equal volumes are ordered by their least vertex (X,Y,Z).</summary>
    public sealed class MorphRemovedBody
    {
        internal static readonly MorphRemovedBody[] Empty = new MorphRemovedBody[0];
        public int Id { get; internal set; }
        public double VolumeMm3 { get; internal set; }
        public MeshData Mesh { get; internal set; }
        public V3 Minimum { get; internal set; }
        public V3 Maximum { get; internal set; }
        public int TriangleCount { get { return Mesh.Indices.Length / 3; } }
        internal V3 LeastVertex;
        internal MorphRemovedBody() { }
    }
}
