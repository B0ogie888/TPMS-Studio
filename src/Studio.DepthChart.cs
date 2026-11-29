using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TpmsStudio
{
    internal sealed class DepthSection
    {
        internal StreamGeometry Material, Selection, Outline;
        internal BitmapSource Layers;
        internal double XMin, XMax, YMin, YMax, Plane;
        internal string XAxis,YAxis,CutAxis;
        internal double[] Stops;

        static double At(V3 p,int axis) { return axis==0?p.X:axis==1?p.Y:p.Z; }
        static V3 Point3(int u,int v,double x,double y,double plane)
        {
            return new V3(u==0?x:v==0?y:plane, u==1?x:v==1?y:plane, u==2?x:v==2?y:plane);
        }

        internal static DepthSection Create(Spec spec, MeshData boundary, DepthProfile profile, DepthResult result,CancellationToken token)
        {
            int face=profile.FaceIndices[0]*3;
            V3 a=boundary.Vertices[boundary.Indices[face]],b=boundary.Vertices[boundary.Indices[face+1]],c=boundary.Vertices[boundary.Indices[face+2]];
            var normal=V3.Cross(V3.Minus(b,a),V3.Minus(c,a));
            int cut=Math.Abs(normal.X)<=Math.Abs(normal.Y)?0:1;
            if(Math.Abs(normal.Z)<Math.Abs(At(normal,cut)))cut=2;
            int u=cut==0?1:0, v=3-cut-u;
            double[] lo={spec.XMin,spec.YMin,spec.ZMin},hi={spec.XMax,spec.YMax,spec.ZMax};
            double plane=(At(a,cut)+At(b,cut)+At(c,cut))/3;
            double middle=(lo[cut]+hi[cut])/2;
            foreach(int id in profile.FaceIndices)
            {
                int i=3*id;
                double p=At(boundary.Vertices[boundary.Indices[i]],cut),q=At(boundary.Vertices[boundary.Indices[i+1]],cut),r=At(boundary.Vertices[boundary.Indices[i+2]],cut);
                if(Math.Min(p,Math.Min(q,r))<middle && Math.Max(p,Math.Max(q,r))>middle){plane=middle;break;}
            }
            var s=new DepthSection { XMin=lo[u],XMax=hi[u],YMin=lo[v],YMax=hi[v],Plane=plane,
                XAxis="XYZ"[u].ToString(),YAxis="XYZ"[v].ToString(),CutAxis="XYZ"[cut].ToString(),
                Stops=GradeSection.StopsFor(0,result.MaximumDepthMm,profile.Centers,profile.Widths) };
            double w=hi[u]-lo[u],h=hi[v]-lo[v];
            double pixel=Math.Max(w/340,h/150);
            int nx=Math.Max(1,(int)Math.Ceiling(w/pixel)),ny=Math.Max(1,(int)Math.Ceiling(h/pixel));
            var rows=new List<double>[ny];
            for(int i=0;i<ny;i++) rows[i]=new List<double>();
            s.Outline=GradeSection.Cut(boundary,null,u,v,cut,plane,delegate(Point from,Point to) {
                if(from.Y==to.Y) return;
                int y0=Math.Max(0,(int)Math.Ceiling((hi[v]-Math.Max(from.Y,to.Y))*ny/h-.5));
                int y1=Math.Min(ny,(int)Math.Ceiling((hi[v]-Math.Min(from.Y,to.Y))*ny/h-.5));
                for(int iy=y0; iy<y1; iy++)
                {
                    double y=hi[v]-(iy+.5)*h/ny;
                    rows[iy].Add(from.X+(y-from.Y)*(to.X-from.X)/(to.Y-from.Y));
                }
            },token);
            s.Material=GradeSection.Cut(result.Mesh,null,u,v,cut,plane,null,token);
            s.Selection=GradeSection.Cut(boundary,profile.FaceIndices,u,v,cut,plane,null,token);
            var colors=new Color[s.Stops.Length-1];
            for(int i=0;i<colors.Length;i++) colors[i]=((SolidColorBrush)GradeChart.BandBrush(i)).Color;
            var pixels=new byte[4*nx*ny];
            for(int iy=0;iy<ny;iy++)
            {
                token.ThrowIfCancellationRequested();
                var row=rows[iy]; row.Sort();
                double y=hi[v]-(iy+.5)*h/ny;
                int intersections=0;
                for(int ix=0;ix<nx;ix++)
                {
                    double x=lo[u]+(ix+.5)*w/nx;
                    while(intersections<row.Count && row[intersections]<=x) intersections++;
                    if((intersections&1)==0)continue;
                    double depth=result.Surface.Distance(Point3(u,v,x,y,plane));
                    int band=0; while(band+1<colors.Length && depth>=s.Stops[band+1])band++;
                    Color color=colors[band]; int offset=4*(iy*nx+ix);
                    pixels[offset]=color.B; pixels[offset+1]=color.G; pixels[offset+2]=color.R; pixels[offset+3]=255;
                }
            }
            s.Layers=BitmapSource.Create(nx,ny,96,96,PixelFormats.Bgra32,null,pixels,nx*4); s.Layers.Freeze();
            return s;
        }
    }

    internal sealed class DepthChart : FrameworkElement
    {
        readonly DepthSection section;
        readonly DepthResult result;
        static readonly CultureInfo Ru=CultureInfo.GetCultureInfo("ru-RU");
        internal DepthChart(DepthSection s,DepthResult data) { section=s;result=data; }
        void Label(DrawingContext dc,string text,double x,double y,bool alignRight=false)
        {
            var label=new FormattedText(text,Ru,FlowDirection.LeftToRight,new Typeface("Segoe UI"),11,Brushes.DarkSlateGray,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(label,new Point(alignRight?x-label.Width:x,y));
        }
        static void Linework(DrawingContext dc,StreamGeometry geometry,MatrixTransform map,Brush color,double width)
        {
            var mapped=geometry.Clone(); mapped.Transform=map; dc.DrawGeometry(null,new Pen(color,width),mapped);
        }
        protected override void OnRender(DrawingContext dc)
        {
            double w=ActualWidth-44,h=ActualHeight;
            if(w<70||h<140) return;
            Label(dc,String.Format(Ru,"Срез {0}{1} при {2} = {3:G4} мм · красный — выбранная поверхность",
                section.XAxis,section.YAxis,section.CutAxis,section.Plane),4,0);
            Label(dc,"Зелёные области — плато, охра — переходы. Тёмные линии — срез материала.",4,14);
            double dx=section.XMax-section.XMin,dy=section.YMax-section.YMin;
            double scale=Math.Min(w/dx,(h-113)/dy);
            var rect=new Rect(30+(w-dx*scale)/2,30,dx*scale,dy*scale);
            dc.DrawImage(section.Layers,rect);
            var map=new MatrixTransform(scale,0,0,-scale,rect.Left-scale*section.XMin,rect.Bottom+scale*section.YMin);
            Linework(dc,section.Material,map,Brushes.DarkSlateGray,.85);
            Linework(dc,section.Outline,map,Brushes.SlateGray,1);
            Linework(dc,section.Selection,map,Brushes.Crimson,2.8);
            Label(dc,"Пористость по глубине, % · ширина интервала "+result.ProfileBinWidthMm.ToString("G4",Ru)+" мм",4,h-79);
            var plot=new Rect(30,h-61,w,42);
            double max=result.MaximumDepthMm;
            if(!(max>0))return;
            for(int i=0;i<section.Stops.Length-1;i++)
            {
                double x=Math.Min(max,section.Stops[i]),end=Math.Min(max,section.Stops[i+1]);
                if(end>x)dc.DrawRectangle(GradeChart.BandBrush(i),null,new Rect(plot.Left+x*w/max,plot.Top,(end-x)*w/max,plot.Height));
            }
            Point? previous=null; bool any=false;
            var pen=new Pen(Brushes.Teal,1.8);
            for(int i=0;i<result.ProfilePercent.Length;i++)
            {
                double value=result.ProfilePercent[i];
                if(double.IsNaN(value)){previous=null;continue;}
                double lo=i*result.ProfileBinWidthMm, hi=Math.Min(max,(i+1)*result.ProfileBinWidthMm);
                double y=plot.Bottom-plot.Height*Math.Max(0,Math.Min(100,value))/100;
                var from=new Point(plot.Left+lo*w/max,y); var to=new Point(plot.Left+hi*w/max,y);
                if(previous.HasValue)dc.DrawLine(pen,previous.Value,from);
                dc.DrawLine(pen,from,to);
                previous=to;any=true;
            }
            if(!any){dc.DrawRectangle(Brushes.WhiteSmoke,null,plot);Label(dc,"Нет интервалов с объёмом исходной детали.",plot.Left+4,plot.Top+12);}
            Label(dc,"100",plot.Left-4,plot.Top-5,true);Label(dc,"0",plot.Left-4,plot.Bottom-9,true);
            Label(dc,"0",plot.Left,plot.Bottom+1);Label(dc,"Глубина от участка, мм",plot.Left+w/2-50,plot.Bottom+1);
            Label(dc,max.ToString("G4",Ru),plot.Right,plot.Bottom+1,true);
        }
    }
}
