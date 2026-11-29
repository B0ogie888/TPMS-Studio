using System;
using System.Threading;
using System.Threading.Tasks;

namespace TpmsStudio
{
    internal static class PoreRouteSeparator
    {
        // Every path between parallel ports must contain a crossing of their
        // complete slab. Opening both ports to the entire planes enlarges the
        // search, so a disconnection also rules out paths between local disks.
        internal static bool Excludes(PoreSpace space, PorePort inlet, PorePort outlet,
                                      double diameter, CancellationToken token)
        {
            if (inlet.Axis != outlet.Axis || inlet.PositionMm == outlet.PositionMm) return false;
            double lo = Math.Min(inlet.PositionMm, outlet.PositionMm);
            double hi = Math.Max(inlet.PositionMm, outlet.PositionMm);
            V3 size = V3.Minus(space.Maximum, space.Minimum);
            double span = Math.Max(size.X, Math.Max(size.Y, size.Z));
            double step = Math.Max(diameter * .43, span / 85);
            var grid = new ClearanceGrid(space, inlet.Axis, lo, hi, step, token);
            return grid.ExcludesPoreDiameter(diameter);
        }
    }

    internal sealed partial class ClearanceGrid
    {
        readonly PoreSpace poreSpace;

        internal ClearanceGrid(PoreSpace space, GradingAxis axis, double from, double to,
                               double requested, CancellationToken token)
            : this(space.Minimum, space.Maximum, axis, from, to, requested, token)
        {
            poreSpace = space;
            margin = Math.Max(margin, space.Guard);
        }

        internal bool ExcludesPoreDiameter(double diameter)
        {
            // This signed field is the minimum of the two signed distances:
            // positive only inside the source and outside the generated solid.
            // Its increase anywhere in a cell is at most the cell half-diagonal.
            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 4 };
            Parallel.For(0, n[2], options, z =>
            {
                for (int y = 0; y < n[1]; y++)
                {
                    token.ThrowIfCancellationRequested();
                    int id = z * layer + y * row;
                    for (int x = 0; x < n[0]; x++, id++)
                        distance[id] = poreSpace.Clearance(Point(id));
                }
            });
            var bound = new MorphClearanceResult { UpperDiameterMm = double.PositiveInfinity };
            ProbeDiameter(diameter, bound);
            return bound.ExcludedDiameterMm <= diameter;
        }
    }
}
