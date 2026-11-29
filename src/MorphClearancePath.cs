using System;
using System.Threading;

namespace TpmsStudio
{
    public static partial class MorphClearance
    {
        /// <summary>Checks the supplied polyline in world millimetres, including the complete
        /// segment between every two points. On success Path is an independent copy in the same
        /// order. Its first and last points lie on the from and to planes to roundoff accuracy.
        /// UpperDiameterMm is positive infinity because this operation examines one route.</summary>
        public static MorphClearanceResult VerifyPath(MeshData mesh, GradingAxis axis, double from, double to,
                                                      V3[] path, CancellationToken token)
        {
            if (mesh == null) throw new ArgumentNullException("mesh");
            if (path == null) throw new ArgumentNullException("path");
            token.ThrowIfCancellationRequested();
            if (!Enum.IsDefined(typeof(GradingAxis), axis) || !Finite(from) || !Finite(to) || !(from < to))
                throw new ArgumentException("Некорректные плоскости проверки траектории.");
            if (path.Length < 2 || path.Length > 100000)
                throw new ArgumentException("Для проверки траектории нужны от 2 до 100 000 точек.", "path");

            var points = (V3[])path.Clone();
            double planeScale = Math.Max(1, Math.Max(Math.Abs(from), Math.Abs(to)));
            // Allow only numeric roundoff in the supplied plane coordinates. Keep all input points unchanged.
            double planeTolerance = Math.Min(64 * 2.2204460492503131e-16 * planeScale, (to - from) / 8);
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                V3 point = points[i];
                if (!Finite(point.X) || !Finite(point.Y) || !Finite(point.Z))
                    throw new ArgumentException("Точка траектории содержит неконечную координату.", "path");
                double coordinate = GradedProfile.Coordinate(point, axis);
                if (coordinate < from - planeTolerance || coordinate > to + planeTolerance)
                    throw new ArgumentException("Траектория выходит за пределы полосы между двумя плоскостями.", "path");
            }
            if (Math.Abs(GradedProfile.Coordinate(points[0], axis) - from) > planeTolerance ||
                Math.Abs(GradedProfile.Coordinate(points[points.Length - 1], axis) - to) > planeTolerance)
                throw new ArgumentException("Первая и последняя точки должны лежать на соответствующих плоскостях плато.", "path");

            var solid = Plate.InspectOutput(mesh, token, null);
            V3 low = solid.Minimum, high = solid.Maximum;
            double scale = Math.Max(1, Math.Max(Math.Max(Math.Abs(low.X), Math.Abs(high.X)),
                Math.Max(Math.Max(Math.Abs(low.Y), Math.Abs(high.Y)), Math.Max(Math.Abs(low.Z), Math.Abs(high.Z)))));
            double margin = 1e-10 * scale;
            double length = 0;
            for (int i = 0; i < points.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                V3 p = points[i];
                if (p.X <= low.X || p.X >= high.X || p.Y <= low.Y || p.Y >= high.Y || p.Z <= low.Z || p.Z >= high.Z ||
                    !solid.Contains(p))
                    throw new ArgumentException("Точка траектории находится вне материала или на его поверхности.", "path");
                if (i > 0)
                {
                    V3 edge = V3.Minus(p, points[i - 1]);
                    length += Math.Sqrt(V3.Dot(edge, edge));
                }
            }
            var result = new MorphClearanceResult {FromMm=from, ToMm=to, UpperDiameterMm=double.PositiveInfinity, Path=new V3[0]};
            const double targetRadiusTolerance = 2.5e-7;
            double fineTolerance = Math.Max(4 * margin, targetRadiusTolerance);
            ClearanceWitness.CertifyPath(solid, points, result, fineTolerance, margin, token, 28);
            if (result.Path.Length == 0 || result.PathDiameterMm - result.LowerDiameterMm > 4 * fineTolerance)
            {
                // A long route parallel to a wall can exhaust the fine subdivision budget.
                // A second certificate can still prove a positive bound for the whole route.
                double coarseTolerance = Math.Max(fineTolerance, length / 50000);
                ClearanceWitness.CertifyPath(solid, points, result, coarseTolerance, margin, token);
            }
            if (result.Path.Length == 0)
                throw new ArgumentException("Не подтверждён положительный зазор на всей траектории внутри материала.", "path");
            return result;
        }

        static bool Finite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }
}
