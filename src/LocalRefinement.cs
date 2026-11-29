using System;
using System.Collections.Generic;

namespace TpmsStudio
{
    public sealed class MeshRefinementStats
    {
        public int BaseCells { get; internal set; }
        public int RefinedCells { get; internal set; }
        public int FineCells { get; internal set; }
        public int CoarseOutsideBlocks { get; internal set; }
        public int CoarsePoreBlocks { get; internal set; }
        public int CoarseMaterialBlocks { get; internal set; }
        public int SampledNodes { get; internal set; }
        public double MinStepMm { get; internal set; }
        public double BaseStepMm { get; internal set; }
    }

    public static partial class Geometry
    {
        sealed partial class Builder
        {
            // Base blocks cover up to 2x2x2 target cells. Only a block containing a
            // possible boundary of the final material needs individual tetrahedra.
            // On the interface to a coarse block the field is homogeneous: no
            // vertex of an extracted sheet can end there, including on a shared edge.
            bool[] blocks, preserveCutOrder;
            int blocksX, blocksY;
            double[] adaptiveBoundary;
            internal MeshRefinementStats Refinement { get; private set; }

            bool ActiveBlock(int x, int y, int z)
            {
                return blocks[(z / 2 * blocksY + y / 2) * blocksX + x / 2];
            }

            void BuildRefinementPlan()
            {
                blocksX = (nx + 1)/2;
                blocksY = (ny + 1)/2;
                blocks = new bool[blocksX * blocksY * ((nz + 1)/2)];
                if (adaptiveBoundary!=null) preserveCutOrder = new bool[blocks.Length];
                var stats = new MeshRefinementStats { BaseCells = blocks.Length, MinStepMm = double.PositiveInfinity };
                var sampled = new bool[strideZ*(nz+1)];
                int block = 0;
                for (int z = 0; z < nz; z += 2)
                    for (int y = 0; y < ny; y += 2)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int x = 0; x < nx; x += 2, block++)
                        {
                            int x1 = Math.Min(x+2,nx), y1 = Math.Min(y+2,ny), z1 = Math.Min(z+2,nz);
                            stats.BaseStepMm = Math.Max(stats.BaseStepMm, Math.Max(ax.P[x1]-ax.P[x],
                                Math.Max(ay.P[y1]-ay.P[y],az.P[z1]-az.P[z])));
                            bool cutHost = x==0 || y==0 || z==0 || x1==nx || y1==ny || z1==nz;
                            if (adaptiveBoundary != null)
                            {
                                double hostLow = double.PositiveInfinity, hostHigh = double.NegativeInfinity;
                                for (int iz=z; iz<=z1; iz++)
                                    for (int iy=y; iy<=y1; iy++)
                                    {
                                        int row = iz*strideZ + iy*strideY;
                                        for (int ix=x; ix<=x1; ix++)
                                        {
                                            double d = adaptiveBoundary[row+ix];
                                            hostLow = Math.Min(hostLow,d);
                                            hostHigh = Math.Max(hostHigh,d);
                                        }
                                    }
                                if (hostLow>0) { stats.CoarseOutsideBlocks++; continue; }
                                cutHost |= hostHigh>=0;
                            }
                            // An analytic enclosure often certifies a pore without sampling
                            // a child vertex. Near the STL we inspect the nested samples.
                            if (!cutHost && ProvenPore(x,y,z,x1,y1,z1))
                            { stats.CoarsePoreBlocks++; continue; }
                            double low=double.PositiveInfinity, high=double.NegativeInfinity;
                            for (int iz=z; iz<=z1; iz++)
                                for (int iy=y; iy<=y1; iy++)
                                {
                                    int row = iz*strideZ+iy*strideY;
                                    for (int ix=x; ix<=x1; ix++)
                                    {
                                        int id = row+ix;
                                        if (!sampled[id])
                                        {
                                            StoreSample(id,new V3(ax.P[ix],ay.P[iy],az.P[iz]),Distance(ix,iy,iz));
                                            sampled[id] = true;
                                            stats.SampledNodes++;
                                        }
                                        low=Math.Min(low,field[id]); high=Math.Max(high,field[id]);
                                    }
                                }
                            // Include the mid-edge, face-centre and interior probes: a thin
                            // wall or a narrow pore may be invisible at all eight base corners.
                            if ((!cutHost || depthWall==null) && (low>half || high < -half))
                            {
                                if (cutHost && preserveCutOrder!=null) preserveCutOrder[block]=true;
                                stats.CoarsePoreBlocks++;
                                continue;
                            }
                            if (!cutHost && low > -half && high < half)
                            { stats.CoarseMaterialBlocks++; continue; }
                            blocks[block] = true;
                            stats.RefinedCells++;
                            stats.FineCells += (x1-x)*(y1-y)*(z1-z);
                            stats.MinStepMm = Math.Min(stats.MinStepMm, Math.Min(MinStep(ax.P,x,x1),
                                Math.Min(MinStep(ay.P,y,y1),MinStep(az.P,z,z1))));
                        }
                    }
                if (stats.RefinedCells==0) stats.MinStepMm=0;
                Refinement=stats;
            }

            // A homogeneous pore has no TPMS triangles. The source clipper chooses
            // shared face diagonals by first-use order of its edge IDs. Reserve just
            // those IDs in the original order, without constructing a fine TPMS mesh,
            // to keep the neighboring nonempty clipped cells exactly reproducible.
            void ReserveCutEdges()
            {
                for (int t=0;t<Cells.Length;t+=4)
                {
                    bool inside=false,outside=false;
                    for(int i=0;i<4;i++)
                    {
                        int id=corners[Cells[t+i]];
                        originalTet[i]=id;
                        inside |= boundary[id]<0;
                        outside |= boundary[id]>0;
                    }
                    if(!inside || !outside) continue;
                    for(int i=0;i<OrientedFaces.Length;i+=3)
                        for(int j=0;j<3;j++)
                        {
                            int a=originalTet[OrientedFaces[i+j]], b=originalTet[OrientedFaces[i+(j+1)%3]];
                            if(boundary[a]*boundary[b]>=0) continue;
                            long key=((long)Math.Min(a,b)<<32)|(uint)Math.Max(a,b);
                            if(!boundaryNodes.ContainsKey(key)) boundaryNodes.Add(key,~nextNode++);
                        }
                }
            }

            static double MinStep(double[] p,int start,int end)
            {
                double value=p[start+1]-p[start];
                for (int i=start+1;i<end;i++) value=Math.Min(value,p[i+1]-p[i]);
                return value;
            }

            // The six Freudenthal tetrahedra have just seven forward edge directions.
            // Count the strict STL cuts before allocation. Snapping a corner to zero
            // can only reduce this bound; no grid-node array needs a doubling copy.
            int CountDomainCrossings(double[] distances)
            {
                int count=0;
                for (int z=0;z<=nz;z++)
                    for (int y=0;y<=ny;y++)
                    {
                        cancel.ThrowIfCancellationRequested();
                        for (int x=0;x<=nx;x++)
                        {
                            int i=z*strideZ+y*strideY+x;
                            for (int code=1;code<8;code++)
                            {
                                int dx=code&1, dy=(code>>1)&1, dz=code>>2;
                                if(x+dx<=nx && y+dy<=ny && z+dz<=nz &&
                                   distances[i]*distances[i+dx+dy*strideY+dz*strideZ]<0) count++;
                            }
                        }
                    }
                return count;
            }

            readonly List<KeyValuePair<long,int>> boundaryFrontier = new List<KeyValuePair<long,int>>();
            void FinishLocalLayer(int z)
            {
                // Future cells share only the upper face of this slab. Faces with
                // all-zero boundary nodes are capped after the final layer, so keep
                // their vertex and two-level intersection references as well.
                int top=(z+1)*strideZ;
                boundaryFrontier.Clear();
                foreach (var edge in boundaryNodes)
                    if ((int)(edge.Key>>32)>=top) boundaryFrontier.Add(edge);
                boundaryNodes.Clear();
                foreach (var edge in boundaryFrontier) boundaryNodes.Add(edge.Key,edge.Value);
                boundaryFrontier.Clear();
                foreach (var edge in cache)
                {
                    int a=(int)(edge.Key>>32), b=(int)((uint)edge.Key>>1);
                    if ((NodePosition(a).Z==az.P[z+1] && NodePosition(b).Z==az.P[z+1]) ||
                        (b<boundary.Length && boundary[a]==0 && boundary[b]==0)) boundaryFrontier.Add(edge);
                }
                cache.Clear();
                foreach (var edge in boundaryFrontier) cache.Add(edge.Key,edge.Value);
            }

            // A flat imported CAD part keeps its original inset footprint, oriented
            // prism diagonals and caps. Only the axial subdivision of a homogeneous
            // pair can be omitted; the explicit footprint never needs SDF clipping.
            bool RefinePrismPair(int a,int b,int c,int stride,int z)
            {
                int layers=Math.Min(2,nz-z);
                double low=double.PositiveInfinity, high=double.NegativeInfinity;
                for(int dz=0;dz<=layers;dz++,a+=stride,b+=stride,c+=stride)
                {
                    low=Math.Min(low, Math.Min(field[a],Math.Min(field[b],field[c])));
                    high=Math.Max(high, Math.Max(field[a],Math.Max(field[b],field[c])));
                }
                Refinement.BaseCells++;
                Refinement.BaseStepMm=Math.Max(Refinement.BaseStepMm,az.P[z+layers]-az.P[z]);
                if(low>half || high< -half) {Refinement.CoarsePoreBlocks++; return false;}
                if(low> -half && high<half) {Refinement.CoarseMaterialBlocks++; return false;}
                Refinement.RefinedCells++;
                Refinement.FineCells+=layers;
                Refinement.MinStepMm=Math.Min(Refinement.MinStepMm,MinStep(az.P,z,z+layers));
                return true;
            }

            // Taylor enclosure of the raw trigonometric field over this physical block.
            // The Hessian operator norm is bounded by the largest absolute row sum.
            // Both the value and the gradient denominator of the wall offset are enclosed.
            bool ProvenPore(int x,int y,int z,int x1,int y1,int z1)
            {
                if (localHalf!=null) return false;
                double dx=ax.P[x1]-ax.P[x], dy=ay.P[y1]-ay.P[y], dz=az.P[z1]-az.P[z];
                double r=.5*k*Math.Sqrt(dx*dx+dy*dy+dz*dz);
                double px=k*(ax.P[x]+dx*.5), py=k*(ay.P[y]+dy*.5), pz=k*(az.P[z]+dz*.5);
                V3 g;
                double value=EvaluateField(spec.Kind,Math.Sin(px),Math.Sin(py),Math.Sin(pz),
                    Math.Cos(px),Math.Cos(py),Math.Cos(pz),out g);
                double gradient=Math.Sqrt(V3.Dot(g,g)), hessian;
                switch (spec.Kind)
                {
                    case SurfaceKind.SchwarzP: hessian=1; break;
                    case SurfaceKind.Gyroid: hessian=4; break;
                    case SurfaceKind.Diamond: hessian=12; break;
                    case SurfaceKind.IWP: hessian=12; break;
                    case SurfaceKind.Neovius: hessian=15; break;
                    case SurfaceKind.FischerKochS: hessian=16; break;
                    case SurfaceKind.FRD: hessian=32; break;
                    // Row-sum bounds of the mixed, paired and single harmonics are 16, 16 and 4.
                    case SurfaceKind.SplitP: hessian=23; break; // 1.1*16 + 0.2*16 + 0.4*4 = 22.4.
                    case SurfaceKind.Lidinoid: hessian=32; break;
                    case SurfaceKind.I2Y: hessian=48; break; // 2*16 + 16.
                    case SurfaceKind.SchwarzCLP: hessian=3.2; break; // Absolute row sums <= 2.4, 3.2, 3.2.
                    case SurfaceKind.PMY: hessian=15; break; // Each row is bounded by 6 + 6 + 3.
                    default: return false;
                }
                double variation=r*(gradient+.5*hessian*r);
                double level=k*half*Math.Max(.5,gradient+hessian*r);
                return Math.Abs(value)>variation+level+1e-10;
            }
        }
    }
}
