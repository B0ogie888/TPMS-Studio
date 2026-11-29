using System;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace TpmsStudio
{
    internal sealed class GradeSection
    {
        internal StreamGeometry Contours;
        internal double Min, Max, CrossMin, CrossMax, Plane;
        internal string Axis, CutAxis, CrossAxis;
        internal double[] Stops;

        static double Coordinate(V3 p, int axis) { return axis == 0 ? p.X : axis == 1 ? p.Y : p.Z; }

        internal static double[] StopsFor(double min, double max, double[] centers, double[] widths)
        {
            var stops = new double[centers.Length*2+2];
            stops[0] = min; stops[stops.Length-1] = max;
            for (int i=0; i<centers.Length; i++)
            {
                stops[1+2*i] = centers[i]-widths[i]/2;
                stops[2+2*i] = centers[i]+widths[i]/2;
            }
            return stops;
        }

        internal static GradeSection FromMesh(MeshData mesh, Spec spec, GradingAxis direction, double[] centers,
            double[] widths, CancellationToken token)
        {
            int axis = (int)direction;
            int vertical = axis == 2 ? 1 : 2, cut = 3-axis-vertical;
            double[] min = {spec.XMin, spec.YMin, spec.ZMin}, max = {spec.XMax,spec.YMax,spec.ZMax};
            double plane = min[cut]+(max[cut]-min[cut])/2;
            var section = new GradeSection {
                Contours = new StreamGeometry(), Min = min[axis], Max = max[axis],
                CrossMin = min[vertical], CrossMax = max[vertical], Axis = "XYZ"[axis].ToString(),
                CutAxis = "XYZ"[cut].ToString(), CrossAxis = "XYZ"[vertical].ToString(), Plane = plane,
                Stops = StopsFor(min[axis], max[axis], centers, widths)
            };
            section.Contours=Cut(mesh,null,axis,vertical,cut,plane,null,token);
            return section;
        }

        internal static StreamGeometry Cut(MeshData mesh, int[] faceIds, int axis, int vertical, int cut, double plane,
            Action<Point,Point> visit, CancellationToken token)
        {
            var geometry=new StreamGeometry();
            using (var path = geometry.Open())
            {
                var vertices = new V3[3];
                var offsets = new double[3];
                int count = faceIds == null ? mesh.Indices.Length/3 : faceIds.Length;
                for (int face = 0; face < count; face++)
                {
                    if ((face & 2047) == 0) token.ThrowIfCancellationRequested();
                    int i = 3*(faceIds == null ? face : faceIds[face]);
                    for (int j = 0; j < 3; j++)
                    {
                        vertices[j] = mesh.Vertices[mesh.Indices[i+j]];
                        offsets[j] = Coordinate(vertices[j], cut)-plane;
                    }
                    if ((offsets[0]<0)==(offsets[1]<0) && (offsets[1]<0)==(offsets[2]<0)) continue;
                    Point first = new Point();
                    bool haveFirst = false;
                    // A plane passing through a mesh edge is resolved from its negative side.
                    for (int j = 0; j < 3; j++)
                    {
                        int k=(j+1)%3;
                        if ((offsets[j]<0)==(offsets[k]<0)) continue;
                        double t = offsets[j] / (offsets[j]-offsets[k]);
                        V3 a=vertices[j], b=vertices[k];
                        var point = new Point(Coordinate(a,axis) + t*(Coordinate(b,axis)-Coordinate(a,axis)),
                            Coordinate(a,vertical) + t*(Coordinate(b,vertical)-Coordinate(a,vertical)));
                        if (!haveFirst) { first=point; haveFirst=true; }
                        else if (point!=first) { path.BeginFigure(first,false,false); path.LineTo(point,true,false); if (visit != null) visit(first,point); }
                    }
                }
            }
            geometry.Freeze();
            return geometry;
        }
    }

    internal sealed class GradeChart : FrameworkElement
    {
        static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");
        static readonly Brush Ink = Frozen(29,63,61), Trace = Frozen(13,105,94);
        static readonly Brush[] Bands = {Frozen(166,197,185), Frozen(239,209,160), Frozen(183,209,200),
            Frozen(239,209,160), Frozen(207,227,218), Frozen(239,209,160), Frozen(218,233,225)};
        static readonly Typeface Face = new Typeface("Segoe UI");
        readonly GradeSection section;
        readonly GradedReport report;
        readonly double window;

        internal GradeChart(GradeSection section, GradedReport report, double window)
        {
            this.section = section;
            this.report = report;
            this.window = window;
            ToolTip = "Верхний рисунок — контуры материала в центральной плоскости. Охрой показаны переходы. " +
                "Нижняя кривая — доля пустого объёма в окне длиной в один период.";
        }

        static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r,g,b)); brush.Freeze(); return brush;
        }
        internal static Brush BandBrush(int i) { return Bands[i]; }

        void Label(DrawingContext dc, string text, double x, double y, bool right)
        {
            var label = new FormattedText(text,Ru,FlowDirection.LeftToRight,Face,11,Ink,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(label,new Point(right ? x-label.Width : x,y));
        }
        void DrawBands(DrawingContext dc, Rect r)
        {
            for (int i=0; i<section.Stops.Length-1; i++)
            {
                double x = r.Left + (section.Stops[i]-section.Min)*r.Width/(section.Max-section.Min);
                double end = r.Left + (section.Stops[i+1]-section.Min)*r.Width/(section.Max-section.Min);
                dc.DrawRectangle(Bands[i], null, new Rect(x,r.Top,Math.Max(0,end-x),r.Height));
            }
        }

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            double available = ActualWidth-42;
            if (available<40 || ActualHeight<105) return;
            double span = section.Max-section.Min, cross = section.CrossMax-section.CrossMin;
            double sliceHeight = ActualHeight-94;
            double width = Math.Min(available, Math.Max(270, sliceHeight*span/cross));
            double left = 31+(available-width)/2;
            double sx = width/span, sy = Math.Min(sx,sliceHeight/cross);
            string caption = String.Format(Ru,"Срез при {0} = {1:G5} мм · охра — переходы",section.CutAxis,section.Plane);
            if (sy < sx * .999) caption += String.Format(Ru," · масштаб {0} ×{1:G2}",section.CrossAxis,sy/sx);
            Label(dc,caption,31,0,false);
            var slice = new Rect(left,15+(sliceHeight-cross*sy)/2,width,cross*sy);
            DrawBands(dc,slice);
            dc.PushClip(new RectangleGeometry(slice));
            var mapped = section.Contours.Clone();
            mapped.Transform = new MatrixTransform(sx,0,0,-sy,left-sx*section.Min,slice.Bottom+sy*section.CrossMin);
            dc.DrawGeometry(null,new Pen(Ink,.95),mapped);
            dc.Pop();
            Label(dc,"Пористость по сетке, % · окно " + window.ToString("G4",Ru) + " мм",31,sliceHeight+17,false);
            var plot = new Rect(left,sliceHeight+33,width,42);
            DrawBands(dc,plot);
            var stroke = new Pen(Trace,1.7);
            Point? last = null;
            bool any = false;
            for (int i=0; i<report.ProfilePercent.Length; i++)
            {
                double percent = report.ProfilePercent[i];
                if (double.IsNaN(percent)) { last=null; continue; }
                any = true;
                var p = new Point(plot.Left+(report.ProfilePositionMm[i]-section.Min)*width/span,
                    plot.Bottom-plot.Height*Math.Max(0,Math.Min(100,percent))/100);
                if (last.HasValue) dc.DrawLine(stroke,last.Value,p);
                else dc.DrawEllipse(Trace,null,p,1.6,1.6);
                last=p;
            }
            if (!any)
            {
                string note = span < window ? "Длина детали меньше периода: нет полного окна." :
                    "В окнах измерения нет объёма детали.";
                dc.DrawRectangle(Brushes.WhiteSmoke,null,plot);
                Label(dc,note,plot.Left+4,plot.Top+12,false);
            }
            Label(dc,"100",left-4,plot.Top-5,true); Label(dc,"0",left-4,plot.Bottom-9,true);
            Label(dc,section.Min.ToString("G4",Ru),left,plot.Bottom+1,false);
            Label(dc,section.Axis + ", мм",left+width/2-14,plot.Bottom+1,false);
            Label(dc,section.Max.ToString("G4",Ru),plot.Right,plot.Bottom+1,true);
        }
    }
}
