using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;

namespace TpmsStudio
{
    public sealed partial class Preview
    {
        MeshData poreSectionHost, poreSectionWalls;
        sealed class PoreCut
        {
            internal GradingAxis Axis;
            internal double Position;
            internal System.Windows.Media.Geometry Openings;
            internal StreamGeometry Walls;
        }
        readonly PoreCut[] poreCuts = new PoreCut[2];

        internal void SetPoreGeometry(MeshData walls, Plate host)
        {
            poreSectionWalls = walls;
            poreSectionHost = host == null || walls == null ? null : host.BoundaryMesh;
            Array.Clear(poreCuts, 0, poreCuts.Length);
        }

        // Even-odd filling of these trapezoids implements a vertical parity ray.
        // It works for islands and holes without stitching nearly equal STL edges.
        static StreamGeometry SectionInterior(MeshData mesh, int a, int b, int normal, double position,
                                              double bottom, out StreamGeometry contour)
        {
            var fill = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var drawing = fill.Open())
            {
                contour = GradeSection.Cut(mesh, null, a, b, normal, position, (p,q) =>
                {
                    if (p.X == q.X) return;
                    drawing.BeginFigure(p, true, true);
                    drawing.LineTo(q, false, false);
                    drawing.LineTo(new Point(q.X, bottom), false, false);
                    drawing.LineTo(new Point(p.X, bottom), false, false);
                }, CancellationToken.None);
            }
            fill.Freeze();
            return fill;
        }

        PoreCut MakePoreCut(GradingAxis axis, double position)
        {
            int normal = (int)axis, a = (normal + 1) % 3, b = (normal + 2) % 3;
            double[] lo = { poreBounds.XMin, poreBounds.YMin, poreBounds.ZMin };
            double[] hi = { poreBounds.XMax, poreBounds.YMax, poreBounds.ZMax };
            var cut = new PoreCut { Axis = axis, Position = position };
            System.Windows.Media.Geometry host;
            if (poreSectionHost == null)
                host = new RectangleGeometry(new Rect(new Point(lo[a], lo[b]), new Point(hi[a], hi[b])));
            else
            {
                StreamGeometry unused;
                host = SectionInterior(poreSectionHost, a, b, normal, position, lo[b], out unused);
            }
            var walls = SectionInterior(poreSectionWalls, a, b, normal, position, lo[b], out cut.Walls);
            cut.Openings = new CombinedGeometry(GeometryCombineMode.Exclude, host, walls);
            cut.Openings.Freeze();
            return cut;
        }

        void DrawPoreSection(DrawingContext dc, GradingAxis axis, double position, Func<V3,Point> project,
                             Brush ink, bool editing)
        {
            if (!editing || poreSectionWalls == null) return;
            PoreCut cut = poreCuts[activePore];
            if (cut == null || cut.Axis != axis || cut.Position != position)
                poreCuts[activePore] = cut = MakePoreCut(axis, position);
            int normal = (int)axis, a = (normal + 1) % 3, b = (normal + 2) % 3;
            double[] origin = new double[3];
            origin[normal] = position;
            Point o = project(new V3(origin[0], origin[1], origin[2]));
            origin[a] = 1;
            Vector u = project(new V3(origin[0], origin[1], origin[2])) - o;
            origin[a] = 0;
            origin[b] = 1;
            Vector v = project(new V3(origin[0], origin[1], origin[2])) - o;
            var matrix = new Matrix(u.X, u.Y, v.X, v.Y, o.X, o.Y);
            if (!matrix.HasInverse) return;
            double scale = Math.Max(u.Length, v.Length);
            dc.PushTransform(new MatrixTransform(matrix));
            dc.PushOpacity(.68);
            dc.DrawGeometry(ink, null, cut.Openings);
            dc.Pop();
            dc.DrawGeometry(null, new Pen(Brushes.WhiteSmoke, .7 / scale), cut.Walls);
            dc.Pop();
        }
    }
}
