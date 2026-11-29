using System;
using System.Threading;

namespace TpmsStudio
{
    internal sealed class MorphField
    {
        readonly SurfaceKind from, to;
        readonly double toScale;
        readonly bool legacyBlend;
        readonly GradingAxis axis;
        readonly double left, width, k;
        readonly int sign;
        readonly double[] walls;

        internal MorphField(Spec spec, MorphProfile profile, int sign, double[] walls)
        {
            from = profile.FromKind;
            to = profile.ToKind;
            legacyBlend = profile.UsesLegacyBlend;
            toScale = Math.Sqrt(MeanSquare(from) / MeanSquare(to));
            axis = profile.Axis;
            left = profile.Center - profile.Width/2;
            width = profile.Width;
            k = 2*Math.PI/spec.Period;
            this.sign = sign;
            this.walls = walls;
        }

        // Mean square over one complete periodic cell. The Fourier terms in each nodal
        // equation are orthogonal. Matching amplitudes gives each family equal weight
        // at the middle of the blend regardless of the coefficients in its equation.
        internal static double MeanSquare(SurfaceKind kind)
        {
            switch (kind)
            {
                case SurfaceKind.Gyroid: return 3.0/4;
                case SurfaceKind.Diamond: return 1.0/2;
                case SurfaceKind.SchwarzP: return 3.0/2;
                case SurfaceKind.Neovius: return 31.0/2;
                case SurfaceKind.IWP: return 9.0/2;
                case SurfaceKind.FischerKochS: return 3.0/8;
                case SurfaceKind.FRD: return 11.0/4;
                // Mean squares of the mixed, paired and single sums are 3/8, 3/4 and 3/2.
                case SurfaceKind.SplitP: return 579.0/800;
                case SurfaceKind.Lidinoid: return 243.0/200; // Includes the squared constant 0.3.
                case SurfaceKind.I2Y: return 9.0/4; // 4 * 3/8 + 3/4.
                case SurfaceKind.SchwarzCLP: return 209.0/800; // 1/4 + 0.3²/8.
                case SurfaceKind.PMY: return 5.0/4; // 4/8 + 3/4.
                default: throw new ArgumentOutOfRangeException("kind");
            }
        }

        internal double WallAt(V3 point)
        {
            double position = 4 * (GradedProfile.Coordinate(point,axis) - left) / width;
            if (position <= 0) return walls[0];
            if (position >= 4) return walls[4];
            int index = (int)position;
            double t = position-index;
            t = t*t*(3-2*t);
            return walls[index] + t*(walls[index+1]-walls[index]);
        }

        internal double Distance(V3 point, double sx, double sy, double sz, double cx, double cy, double cz)
        {
            V3 gradient;
            double scale;
            double f = Field(GradedProfile.Coordinate(point, axis), sx,sy,sz,cx,cy,cz, out gradient, out scale);
            return f / (k * Math.Max(.5 * scale, Math.Sqrt(V3.Dot(gradient,gradient))));
        }

        double Field(double u, double sx, double sy, double sz, double cx, double cy, double cz,
            out V3 gradient, out double scale)
        {
            double t = (u-left)/width;
            if (t <= 0)
            {
                scale = 1;
                return Geometry.EvaluateField(from, sx,sy,sz,cx,cy,cz,out gradient);
            }
            V3 endGradient;
            double endField = Geometry.EvaluateField(to, sx,sy,sz,cx,cy,cz,out endGradient);
            double d = sign * toScale;
            if (t >= 1)
            {
                scale = toScale;
                gradient = new V3(d*endGradient.X, d*endGradient.Y, d*endGradient.Z);
                return d*endField;
            }
            V3 startGradient;
            double startField = Geometry.EvaluateField(from, sx,sy,sz,cx,cy,cz,out startGradient);
            double w, slope;
            if (legacyBlend)
            {
                // Preserve the field used by projects with the original transition.
                w = t*t*(3-2*t);
                slope = 6*t*(1-t);
            }
            else
            {
                // Both derivatives vanish at either end. The gradient-normalized wall
                // distance therefore joins its pure plateau with a continuous first derivative.
                w = t*t*t*(10+t*(6*t-15));
                slope = 30*t*t*(1-t)*(1-t);
            }
            double wc = 1-w;
            scale = wc + w*toScale;
            gradient = new V3(wc*startGradient.X + w*d*endGradient.X, wc*startGradient.Y + w*d*endGradient.Y,
                              wc*startGradient.Z + w*d*endGradient.Z);
            // Chain-rule contribution in phase coordinates q = 2*pi*x/period.
            double along = slope*(d*endField-startField)/(k*width);
            if (axis == GradingAxis.X) gradient.X += along;
            else if (axis == GradingAxis.Y) gradient.Y += along;
            else gradient.Z += along;
            return wc*startField + w*d*endField;
        }

        internal double PhaseField(V3 q, out V3 gradient, out double scale)
        {
            return Field(GradedProfile.Coordinate(q,axis)/k, Math.Sin(q.X),Math.Sin(q.Y),Math.Sin(q.Z),
                Math.Cos(q.X),Math.Cos(q.Y),Math.Cos(q.Z),out gradient,out scale);
        }

        // Project seeds onto the implicit mid-surface. The two signs of the pure
        // destination field describe exactly the same sheet. Pick the better-conditioned
        // interpolation over one transverse period without moving either end surface.
        internal double SampleGradient(Spec spec, CancellationToken token, out double positionMm)
        {
            // Fix the validation lattice independently of the output mesh resolution.
            const int lateral = 24;
            int longitudinal = Math.Min(192, Math.Max(16,(int)Math.Ceiling(width/spec.Period*lateral)));
            if ((longitudinal & 1) != 0) longitudinal++;
            double minimum = double.PositiveInfinity;
            positionMm = double.NaN;
            for (int i = 0; i <= longitudinal; i++)
            {
                token.ThrowIfCancellationRequested();
                double u = k * (left + width * i / longitudinal);
                for (int j = 0; j < lateral; j++)
                for (int m = 0; m < lateral; m++)
                {
                    double v = 2*Math.PI*j/lateral, w = 2*Math.PI*m/lateral;
                    V3 q = axis == GradingAxis.X ? new V3(u,v,w) :
                        axis == GradingAxis.Y ? new V3(w,u,v) : new V3(v,w,u);
                    V3 gradient;
                    double scale;
                    double f = PhaseField(q,out gradient,out scale);
                    if (Math.Abs(f) > .3*scale) continue;
                    for (int iteration = 0; iteration < 5; iteration++)
                    {
                        double square = V3.Dot(gradient,gradient);
                        if (Math.Abs(f) < 1e-5*scale)
                        {
                            double magnitude = Math.Sqrt(square)/scale;
                            double coordinate = GradedProfile.Coordinate(q,axis)/k;
                            if (coordinate >= left && coordinate <= left + width && magnitude < minimum)
                            {
                                minimum = magnitude;
                                positionMm = coordinate;
                            }
                            break;
                        }
                        if (square < 1e-12) break;
                        double move = f/square;
                        if (Math.Abs(move)*Math.Sqrt(square) > .45) break;
                        q = new V3(q.X-move*gradient.X,q.Y-move*gradient.Y,q.Z-move*gradient.Z);
                        f = PhaseField(q,out gradient,out scale);
                    }
                }
            }
            return minimum;
        }
    }
}
