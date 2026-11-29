using System;
using System.Threading;

namespace TpmsStudio
{
    public sealed class FamilyPoreComparison
    {
        public PoreRouteResult First { get; private set; }
        public PoreRouteResult Second { get; private set; }
        internal readonly FamilyComparisonResult Models;
        internal readonly PorePort Inlet, Outlet;

        internal FamilyPoreComparison(FamilyComparisonResult models, PorePort inlet, PorePort outlet,
            PoreRouteResult first, PoreRouteResult second)
        {
            Models = models;
            Inlet = inlet;
            Outlet = outlet;
            First = first;
            Second = second;
        }
    }

    public static class FamilyComparisonPores
    {
        public static FamilyPoreComparison Check(FamilyComparisonResult models, PorePort inlet, PorePort outlet,
            double diameterMm, CancellationToken token,
            FamilyPoreComparison previous = null, Action<SurfaceKind> startingFamily = null)
        {
            if (models == null) throw new ArgumentNullException("models");
            if (inlet == null) throw new ArgumentNullException("inlet");
            if (outlet == null) throw new ArgumentNullException("outlet");
            if (!PorePort.Finite(diameterMm) || diameterMm <= 0)
                throw new ArgumentOutOfRangeException("diameterMm");
            token.ThrowIfCancellationRequested();
            var spec = models.DomainSpec;
            var host = models.DomainHost;
            bool reuse = previous != null && models == previous.Models &&
                inlet.Same(previous.Inlet) && outlet.Same(previous.Outlet);
            var first = CheckSample(models.First, spec, host, inlet, outlet, diameterMm, token,
                                    reuse ? previous.First : null, startingFamily);
            var second = CheckSample(models.Second, spec, host, inlet, outlet, diameterMm, token,
                                     reuse ? previous.Second : null, startingFamily);
            token.ThrowIfCancellationRequested();
            return new FamilyPoreComparison(models, inlet, outlet, first, second);
        }

        static PoreRouteResult CheckSample(FamilyComparisonSample sample, Spec spec, Plate host, PorePort inlet,
            PorePort outlet, double diameter, CancellationToken token, PoreRouteResult previous, Action<SurfaceKind> starting)
        {
            token.ThrowIfCancellationRequested();
            if (starting != null) starting(sample.Kind);
            if (previous != null && (previous.Classify(diameter) != ClearanceStatus.Uncertain ||
                                     previous.LastRequested == diameter)) return previous;

            var found = PoreRoute.CheckDiameter(sample.Mesh, spec, host, inlet, outlet, diameter, null, token);
            var witness = previous != null && previous.LowerDiameterMm > found.LowerDiameterMm ? previous : found;
            // Keep the continuous path and its proof, not a second mesh interrogation tree.
            // Different certified bounds can come from successive checks on the exact same ports.
            return new PoreRouteResult {
                Path = witness.Path, LowerDiameterMm = witness.LowerDiameterMm, StepMm = witness.StepMm,
                Bottleneck = witness.Bottleneck, NearestSurface = witness.NearestSurface,
                UpperDiameterMm = previous == null ? found.UpperDiameterMm : Math.Min(previous.UpperDiameterMm,found.UpperDiameterMm),
                StrictExclusion = previous == null ? found.StrictExclusion : Math.Min(previous.StrictExclusion,found.StrictExclusion),
                LastRequested = diameter
            };
        }
    }
}
