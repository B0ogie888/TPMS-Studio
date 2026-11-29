using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal static partial class MorphBandBridge
    {
        sealed class PatchExtent
        {
            internal V3 Origin;
            internal double Low = double.PositiveInfinity, High = double.NegativeInfinity, Volume6;
        }

        // The outer and inner walls of a cut tube are distinct surface patches but
        // bound the same material. Join only patches with a positive-width material
        // interval between them on a regular cross-section just inside each cap.
        internal static void MergeBandInterior(MeshData mesh, GradingAxis axis, double left, double right,
                                               double[] height, int[] parents, CancellationToken token)
        {
            var patches = new Dictionary<int,PatchExtent>();
            for (int f=0; f<parents.Length; f++)
            {
                if ((f & 4095)==0) token.ThrowIfCancellationRequested();
                if (parents[f]<0) continue;
                int group=Find(parents,f), a=mesh.Indices[3*f], b=mesh.Indices[3*f+1], c=mesh.Indices[3*f+2];
                PatchExtent patch;
                if (!patches.TryGetValue(group,out patch))
                    patches.Add(group,patch=new PatchExtent {Origin=mesh.Vertices[a]});
                patch.Low=Math.Min(patch.Low,Math.Min(height[a],Math.Min(height[b],height[c])));
                patch.High=Math.Max(patch.High,Math.Max(height[a],Math.Max(height[b],height[c])));
                patch.Volume6+=V3.Dot(V3.Minus(mesh.Vertices[a],patch.Origin),
                    V3.Cross(V3.Minus(mesh.Vertices[b],patch.Origin),V3.Minus(mesh.Vertices[c],patch.Origin)));
            }
            if (patches.Count < 2) return;
            var levels = (double[])height.Clone();
            Array.Sort(levels);
            double next = right, prior = left;
            foreach (double h in levels)
            {
                if (h > left && h < next) next = h;
                if (h < right && h > prior) prior = h;
            }
            var slices = new SortedSet<double> { InteriorLevel(left,next), InteriorLevel(prior,right) };
            // A wholly enclosed cavity meets neither cap. A section through its
            // interior identifies its surrounding material, including nested islands.
            foreach (var p in patches.Values)
                if (p.Low>left && p.High<right && p.Volume6<0)
                    slices.Add(RegularLevel(levels,p.Low,p.High));
            foreach (double z in slices) MergeSection(mesh,axis,height,z,parents,token);
        }

        static double InteriorLevel(double lo, double hi)
        {
            double mid=lo+(hi-lo)*.5;
            if (!(mid>lo && mid<hi))
                throw new ArgumentException("Сечение слишком близко к вершине STL для надёжного подсчёта тел. Немного сместите границу полосы.");
            return mid;
        }

        // Select a scan line between consecutive vertex coordinates. Such a line
        // never runs along an edge or through a vertex of the section contours.
        static double RegularLevel(double[] sorted, double lo, double hi)
        {
            double mid=InteriorLevel(lo,hi);
            int i=Array.BinarySearch(sorted,mid);
            if (i<0)
            {
                i=~i;
                return InteriorLevel(Math.Max(lo,sorted[i-1]),Math.Min(hi,sorted[i]));
            }
            while (i+1<sorted.Length && sorted[i+1]==mid) i++;
            return InteriorLevel(mid,Math.Min(hi,sorted[i+1]));
        }

        struct SectionEdge
        {
            internal V3 A,B;
            internal int Face;
        }

        struct SectionHit
        {
            internal double X;
            internal int Face;
        }

        static V3 SectionPoint(MeshData mesh, int a, int b, double[] height, double level, GradingAxis axis)
        {
            if (a>b) {int tmp=a; a=b; b=tmp;}
            double t=(level-height[a])/(height[b]-height[a]);
            var p=mesh.Vertices[a];
            var d=V3.Minus(mesh.Vertices[b],p);
            double x=p.X+t*d.X, y=p.Y+t*d.Y, z=p.Z+t*d.Z;
            return axis==GradingAxis.X ? new V3(y,z,0) : axis==GradingAxis.Y ? new V3(z,x,0) : new V3(x,y,0);
        }

        static void MergeSection(MeshData mesh, GradingAxis axis, double[] height, double level, int[] parents,
                                 CancellationToken token)
        {
            var segments=new List<SectionEdge>();
            var neighbors=new Dictionary<long,int>(EdgeKeyComparer.Instance);
            var links=new List<KeyValuePair<int,int>>();
            var ys=new List<double>();
            for (int f=0;f<parents.Length;f++)
            {
                if ((f & 4095)==0) token.ThrowIfCancellationRequested();
                if (parents[f]<0) continue;
                var segment=new SectionEdge {Face=f};
                int found=0;
                for (int j=0;j<3;j++)
                {
                    int a=mesh.Indices[3*f+j], b=mesh.Indices[3*f+(j+1)%3];
                    if ((height[a]>level)==(height[b]>level)) continue;
                    V3 p=SectionPoint(mesh,a,b,height,level,axis);
                    if (found++==0) segment.A=p; else segment.B=p;
                    ys.Add(p.Y);
                    long edge=((long)Math.Min(a,b)<<32) | (uint)Math.Max(a,b);
                    int other;
                    if (neighbors.TryGetValue(edge,out other))
                    {
                        links.Add(new KeyValuePair<int,int>(other,segments.Count));
                        neighbors.Remove(edge);
                    }
                    else neighbors.Add(edge,segments.Count);
                }
                if (found==2) segments.Add(segment);
            }
            if (segments.Count==0) return;
            if (neighbors.Count!=0) throw new ArgumentException("Сечение материала имеет незамкнутый контур.");
            var contours=new int[segments.Count];
            for (int i=0;i<contours.Length;i++) contours[i]=i;
            foreach (var link in links) Union(contours,link.Key,link.Value);
            var representative=new Dictionary<int,SectionEdge>();
            for (int i=0;i<segments.Count;i++)
            {
                int loop=Find(contours,i);
                SectionEdge e=segments[i], old;
                if (!representative.TryGetValue(loop,out old) || Math.Abs(e.A.Y-e.B.Y)>Math.Abs(old.A.Y-old.B.Y))
                    representative[loop]=e;
            }
            var ordinates=ys.ToArray();
            Array.Sort(ordinates);
            var scans=new SortedSet<double>();
            foreach (var edge in representative.Values)
            {
                double a=edge.A.Y, b=edge.B.Y;
                if (a!=b) scans.Add(RegularLevel(ordinates,Math.Min(a,b),Math.Max(a,b)));
            }
            var hits=new List<SectionHit>();
            foreach (double y in scans)
            {
                token.ThrowIfCancellationRequested();
                hits.Clear();
                foreach (var e in segments)
                    if ((e.A.Y>y)!=(e.B.Y>y))
                        hits.Add(new SectionHit {Face=e.Face,X=e.A.X+(y-e.A.Y)/(e.B.Y-e.A.Y)*(e.B.X-e.A.X)});
                hits.Sort((a,b)=>a.X.CompareTo(b.X));
                if ((hits.Count & 1)!=0) throw new ArgumentException("Не удалось определить интервалы материала в сечении.");
                for (int i=0;i<hits.Count;i+=2)
                    if (hits[i+1].X>hits[i].X) Union(parents,hits[i].Face,hits[i+1].Face);
            }
        }
    }
}
