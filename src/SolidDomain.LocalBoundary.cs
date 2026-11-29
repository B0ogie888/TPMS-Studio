using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TpmsStudio
{
    internal sealed partial class SolidDomain
    {
        // Only distances near the source can participate in a clipped tetrahedron.
        // Every corner of a cell touched by a source triangle is within one cell
        // diagonal of that triangle, including the cells on either side of a thin
        // rib or gap. Saturation beyond two diagonals leaves all these samples exact.
        void SampleLocalBoundary(double[] xs, double[] ys, double[] zs, double[] values, CancellationToken token)
        {
            double dx=LargestInterval(xs), dy=LargestInterval(ys), dz=LargestInterval(zs);
            double limit2=4*(dx*dx+dy*dy+dz*dz);
            var options=new ParallelOptions {CancellationToken=token,MaxDegreeOfParallelism=4};
            Parallel.For(0,zs.Length,options,z=>
            {
                var hits=new List<double>();
                for (int y=0;y<ys.Length;y++)
                {
                    token.ThrowIfCancellationRequested();
                    ClearanceRow(ys[y],zs[z],hits);
                    int i=(z*ys.Length+y)*xs.Length, crossing=0;
                    for (int x=0;x<xs.Length;x++)
                    {
                        double px=xs[x];
                        while (crossing<hits.Count && hits[crossing]<=px) crossing++;
                        double best=limit2;
                        Closest(root,new V3(px,ys[y],zs[z]),ref best);
                        values[i+x]=best<=boundaryEpsilon*boundaryEpsilon ? 0 :
                            ((crossing&1)==0 ? 1 : -1)*Math.Sqrt(best);
                    }
                }
            });
        }

        static double LargestInterval(double[] p)
        {
            double step=0;
            for (int i=1;i<p.Length;i++) step=Math.Max(step,p[i]-p[i-1]);
            return step;
        }
    }
}
