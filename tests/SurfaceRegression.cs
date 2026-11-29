using System;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class SurfaceRegression
{
    static void Near(double actual, double expected, double tolerance, string message)
    {
        if (!(Math.Abs(actual - expected) <= tolerance))
            throw new InvalidDataException(message + ": got " + actual + ", expected " + expected);
    }

    // Direct published equations, independent of the generator's double-angle identities.
    static double Reference(SurfaceKind kind, double x, double y, double z)
    {
        if (kind == SurfaceKind.FischerKochS)
            return Math.Cos(2*x) * Math.Sin(y) * Math.Cos(z)
                 + Math.Cos(2*y) * Math.Sin(z) * Math.Cos(x)
                 + Math.Cos(2*z) * Math.Sin(x) * Math.Cos(y);

        double paired = Math.Cos(2*x)*Math.Cos(2*y) + Math.Cos(2*y)*Math.Cos(2*z) + Math.Cos(2*z)*Math.Cos(2*x);
        if (kind == SurfaceKind.FRD)
            return 4 * Math.Cos(x) * Math.Cos(y) * Math.Cos(z) - paired;
        double mixed = Math.Sin(2*x)*Math.Sin(z)*Math.Cos(y) + Math.Sin(2*y)*Math.Sin(x)*Math.Cos(z)
                     + Math.Sin(2*z)*Math.Sin(y)*Math.Cos(x);
        if (kind == SurfaceKind.SplitP)
            return 1.1*mixed - .2*paired - .4*(Math.Cos(2*x) + Math.Cos(2*y) + Math.Cos(2*z));
        if (kind == SurfaceKind.Lidinoid)
            return mixed - paired + .3;
        if (kind == SurfaceKind.I2Y)
            return -(-2*mixed + paired);
        if (kind == SurfaceKind.SchwarzCLP)
            return Math.Sin(y)*Math.Sin(z) - .3*Math.Sin(2*x)*Math.Cos(y)*Math.Cos(z);
        if (kind == SurfaceKind.PMY)
            return 2*Math.Cos(x)*Math.Cos(y)*Math.Cos(z) + Math.Sin(2*x)*Math.Sin(y)
                   + Math.Sin(x)*Math.Sin(2*z) + Math.Sin(2*y)*Math.Sin(z);
        throw new ArgumentOutOfRangeException("kind");
    }

    static double Field(SurfaceKind kind, double x, double y, double z, out V3 gradient)
    {
        return Geometry.EvaluateField(kind, Math.Sin(x), Math.Sin(y), Math.Sin(z),
            Math.Cos(x), Math.Cos(y), Math.Cos(z), out gradient);
    }

    static void CheckField(SurfaceKind kind, double origin)
    {
        V3 gradient;
        bool isFischer = kind == SurfaceKind.FischerKochS;
        Near(Field(kind, 0, 0, 0, out gradient), origin, 1e-14, "Origin value");
        Near(gradient.X, kind == SurfaceKind.SchwarzCLP ? -.6 : isFischer ? 1 : 0, 1e-14, "Origin gradient X");
        Near(gradient.Y, isFischer ? 1 : 0, 1e-14, "Origin gradient Y");
        Near(gradient.Z, isFischer ? 1 : 0, 1e-14, "Origin gradient Z");
        if (kind == SurfaceKind.FRD)
            Near(Field(kind, Math.PI, 0, 0, out gradient), -7, 1e-14, "F-RD Fourier coefficients");
        if (kind == SurfaceKind.SplitP || kind == SurfaceKind.Lidinoid)
        {
            bool split = kind == SurfaceKind.SplitP;
            Near(Field(kind, .5*Math.PI,0,0,out gradient), split ? -.2 : 1.3, 1e-14, "Quarter-period value");
            Near(gradient.Y, split ? 2.2 : 2, 1e-14, "Sign and orientation of mixed harmonics");
        }
        if (kind == SurfaceKind.I2Y)
        {
            Near(Field(kind, .5*Math.PI,0,0,out gradient), 1, 1e-14, "I2-Y quarter-period value");
            Near(gradient.Y, 4, 1e-14, "I2-Y zero-set orientation");
        }
        const double h = 1e-5;
        for (int i = 0; i < 43; i++)
        {
            double x = .013 + i*.312, y = -.41 - i*.785, z = .73 + i*.227;
            double f = Field(kind, x, y, z, out gradient);
            Near(f, Reference(kind, x, y, z), 1e-13, "Published field");
            Near(gradient.X, (Reference(kind, x+h,y,z) - Reference(kind, x-h,y,z)) / (2*h), 4e-9, "Gradient X");
            Near(gradient.Y, (Reference(kind, x,y+h,z) - Reference(kind, x,y-h,z)) / (2*h), 4e-9, "Gradient Y");
            Near(gradient.Z, (Reference(kind, x,y,z+h) - Reference(kind, x,y,z-h)) / (2*h), 4e-9, "Gradient Z");
            Near(Field(kind, x+2*Math.PI, y, z, out gradient), f, 5e-13, "X periodicity");
            Near(Field(kind, x, y+2*Math.PI, z, out gradient), f, 5e-13, "Y periodicity");
            Near(Field(kind, x, y, z+2*Math.PI, out gradient), f, 5e-13, "Z periodicity");
            if (kind == SurfaceKind.SchwarzCLP)
            {
                Near(Field(kind, x+Math.PI,y,z,out gradient), f, 5e-13, "CLP half-period along X");
                Near(Field(kind, x,y+Math.PI,z,out gradient), -f, 5e-13, "CLP sign reversal after half a period along Y");
                Near(Field(kind, x,y,z+Math.PI,out gradient), -f, 5e-13, "CLP sign reversal after half a period along Z");
                Near(Field(kind, x,z,y,out gradient), f, 1e-13, "CLP reflection between Y and Z");
            }
            else
            {
                Near(Field(kind, y, z, x, out gradient), f, 1e-13, "Cyclic symmetry");
                Near(Field(kind, -x, -y, -z, out gradient), isFischer ? -f : f, 1e-13, "Inversion symmetry");
            }
        }
    }

    static void CheckBox(SurfaceKind kind, string path)
    {
        var spec = new Spec { Kind = kind, XMin = -8, XMax = 0, YMin = -2, YMax = 3, ZMin = -1, ZMax = 2,
            Period = 8, Thickness = .75, Samples = 16 };
        double volume = StlRegression.VerifyExport(Geometry.Build(spec, CancellationToken.None), spec, path);

        spec.XMin += spec.Period;
        spec.XMax += spec.Period;
        double translated = StlRegression.VerifyExport(Geometry.Build(spec, CancellationToken.None), spec, path);
        Near(translated, volume, volume * 1e-5, "Translation by the physical period");

        spec.XMin *= 2; spec.XMax *= 2;
        spec.YMin *= 2; spec.YMax *= 2;
        spec.ZMin *= 2; spec.ZMax *= 2;
        spec.Period *= 2; spec.Thickness *= 2;
        double scaled = StlRegression.VerifyExport(Geometry.Build(spec, CancellationToken.None), spec, path);
        Near(scaled, 8 * translated, scaled * 1e-8, "Scaling the physical period and wall");

        string file = Path.ChangeExtension(path, ".surface.tpms.json");
        try
        {
            ProjectFile.FromSpec(spec, true).Save(file);
            var saved = ProjectFile.Read(file);
            if (saved.version != 2 || saved.surface != kind.ToString() || saved.ToSpec().Kind != kind)
                throw new InvalidDataException("Historical project schema cannot round-trip the new surface name.");
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    internal static void Run(string path, string sleevePath)
    {
        CheckField(SurfaceKind.FischerKochS, 0);
        CheckField(SurfaceKind.FRD, 1);
        CheckField(SurfaceKind.SplitP, -1.8);
        CheckField(SurfaceKind.Lidinoid, -2.7);
        CheckField(SurfaceKind.I2Y, -3);
        CheckField(SurfaceKind.SchwarzCLP, 0);
        CheckField(SurfaceKind.PMY, 2);
        var sleeve = Plate.ReadStl(sleevePath);
        foreach (var kind in new[] { SurfaceKind.FischerKochS, SurfaceKind.FRD, SurfaceKind.SplitP, SurfaceKind.Lidinoid,
                                    SurfaceKind.I2Y, SurfaceKind.SchwarzCLP, SurfaceKind.PMY })
        {
            CheckBox(kind, path);
            var spec = new Spec { Kind = kind, XMin = sleeve.XMin, XMax = sleeve.XMax,
                YMin = sleeve.YMin, YMax = sleeve.YMax, ZMin = sleeve.ZMin, ZMax = sleeve.ZMax,
                Period = 8, Thickness = .75, Samples = 16 };
            const double target = 70;
            var result = Porosity.Build(spec, sleeve, target, CancellationToken.None);
            double volume = StlRegression.VerifyExport(result.Mesh, spec, path);
            double percent = 100 * (1 - volume / sleeve.VolumeMm3);
            Near(percent, target, Porosity.TolerancePercent + 1e-7, "Solid STL porosity");
            Near(result.MaterialCm3, volume / 1000, 1e-7, "Solid STL material volume");
            Console.WriteLine("{0}: 43 phase/gradient checks; solid STL {1:F4}% at wall {2:F5} mm.",
                kind, percent, result.ThicknessMm);
        }
    }
}
