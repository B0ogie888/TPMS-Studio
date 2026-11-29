using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    internal sealed partial class ClearanceGrid
    {
        // Adjacent feasible cells are an optimistic search result. Only a separately
        // certified continuous polyline in the original STL may improve the lower bound.
        internal void RefinePathFromChain(V3[] centers, double leafStep, double targetDiameterMm,
                                          MorphClearanceResult result)
        {
            if (centers == null || centers.Length < 2 || targetDiameterMm <= result.LowerDiameterMm)
                return;
            token.ThrowIfCancellationRequested();
            var route = new List<V3>(centers.Length + 2);
            bool reverse = GradedProfile.Coordinate(centers[0], axis) >
                           GradedProfile.Coordinate(centers[centers.Length - 1], axis);
            V3 first = centers[reverse ? centers.Length - 1 : 0];
            V3 last = centers[reverse ? 0 : centers.Length - 1];
            route.Add(AtPlane(first, result.FromMm));
            for (int i = 0; i < centers.Length; i++)
            {
                if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
                V3 point = centers[reverse ? centers.Length - 1 - i : i];
                double u = GradedProfile.Coordinate(point, axis);
                if (u < result.FromMm) point = AtPlane(point, result.FromMm);
                else if (u > result.ToMm) point = AtPlane(point, result.ToMm);
                AddDistinct(route, point);
            }
            AddDistinct(route, AtPlane(last, result.ToMm));
            if (route.Count < 2) return;

            var candidate = route.ToArray();
            double tolerance = Math.Max(4 * margin, Math.Min(leafStep * .0001, targetDiameterMm * .000002));
            ClearanceWitness.CertifyPath(solid, candidate, result, tolerance, margin, token, 26);
            if (result.LowerDiameterMm >= targetDiameterMm) return;

            // The search cell width can be much smaller than the spacing needed to
            // steer this physical sphere. Resample before optimising the clearance.
            double controlStep = Math.Max(targetDiameterMm / 16, Math.Min(leafStep, targetDiameterMm / 6));
            var witness = new ClearanceWitness(solid, axis, result.FromMm, result.ToMm, controlStep, margin, token);
            witness.TryRequestedRadius(candidate, targetDiameterMm, result);
            if (result.LowerDiameterMm >= targetDiameterMm) return;
            witness.TryRoute(candidate, result);
            if (result.Path != null && result.Path.Length != 0)
                witness.RefineWitness(result);
        }

        static void AddDistinct(List<V3> route, V3 point)
        {
            V3 previous = route[route.Count - 1];
            if (previous.X != point.X || previous.Y != point.Y || previous.Z != point.Z)
                route.Add(point);
        }

        V3 AtPlane(V3 point, double coordinate)
        {
            if (axis == GradingAxis.X) point.X = coordinate;
            else if (axis == GradingAxis.Y) point.Y = coordinate;
            else point.Z = coordinate;
            return point;
        }
    }
}
