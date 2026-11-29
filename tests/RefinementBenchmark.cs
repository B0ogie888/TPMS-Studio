using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using TpmsStudio;

// A new process loads the input, builds via the same APIs as Studio, and exports one STL.
// The OS peak includes the input, calibration and export. No rendering or independent QA runs here.
internal static class RefinementBenchmark
{
    static void Phase(string name)
    {
        using (var process = Process.GetCurrentProcess())
        {
            // No explicit collection: observe the same heap the following phase inherits.
            Console.Error.WriteLine(string.Format(CultureInfo.InvariantCulture,
                "{{\"phase\":\"{0}\",\"working_set_bytes\":{1},\"peak_working_set_bytes\":{2}," +
                "\"managed_heap_bytes\":{3},\"gen0\":{4},\"gen1\":{5},\"gen2\":{6}}}",
                name, process.WorkingSet64, process.PeakWorkingSet64, GC.GetTotalMemory(false),
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)));
        }
    }

    static int Main(string[] args)
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(false);
            bool diagnostics = args.Length == 5 && args[4] == "--phases";
            if ((!diagnostics && args.Length != 4) || (args[0] != "sleeve" && args[0] != "large") ||
                (args[1] != "high" && args[1] != "local"))
                throw new ArgumentException("Expected sleeve|large high|local input output.stl [--phases]");
            var total = Stopwatch.StartNew();
            if (diagnostics) Phase("start");
            Plate host;
            Spec spec;
            MorphProfile morph = null;
            if (args[0] == "sleeve")
            {
                var project = ProjectFile.Read(args[2]);
                spec = project.ToSpec();
                host = project.RestorePlate();
                morph = project.RestoreMorph();
                if (morph == null || morph.FromKind != SurfaceKind.IWP || morph.ToKind != SurfaceKind.FischerKochS ||
                    morph.Axis != GradingAxis.Z || morph.Center != 6 || morph.Width != 6 || morph.TargetPercent != 70 ||
                    spec.Period != 8)
                    throw new InvalidDataException("Expected the I-WP to Fischer-Koch S control sleeve.");
                morph.ConnectedOnly = true;
                morph.BridgeBand = true;
            }
            else
            {
                host = Plate.ReadStl(args[2]);
                spec = new Spec { Kind = SurfaceKind.Diamond, Period = 8, Thickness = 1,
                    XMin = host.XMin, YMin = host.YMin, ZMin = host.ZMin,
                    XMax = host.XMax, YMax = host.YMax, ZMax = host.ZMax };
            }
            spec.Samples = 24;
            spec.LocalRefinement = args[1] == "local";
            if (diagnostics) Phase("imported");
            var timer = Stopwatch.StartNew();
            var token = CancellationToken.None;
            MeshData mesh;
            if (morph == null)
                mesh = Porosity.Build(spec, host, null, token).Mesh;
            else
                mesh = MorphStructures.Build(spec, host, morph, token).Mesh;
            timer.Stop();
            if (diagnostics) Phase("built");
            Geometry.WriteStl(mesh, args[3]);
            total.Stop();
            if (diagnostics) Phase("exported");
            using (var process = Process.GetCurrentProcess())
            {
                process.Refresh();
                var adaptive = mesh.Refinement;
                if (spec.LocalRefinement && adaptive == null)
                    throw new InvalidDataException("The local build did not return refinement statistics.");
                string sampling = adaptive == null ? "null" : string.Format(CultureInfo.InvariantCulture,
                    "{{\"base_cells\":{0},\"refined_cells\":{1},\"fine_cells\":{2},\"base_step_mm\":{3:R}," +
                    "\"min_step_mm\":{4:R},\"coarse_outside\":{5},\"coarse_pores\":{6},\"coarse_material\":{7},\"sampled_nodes\":{8}}}",
                    adaptive.BaseCells, adaptive.RefinedCells, adaptive.FineCells, adaptive.BaseStepMm,
                    adaptive.MinStepMm, adaptive.CoarseOutsideBlocks, adaptive.CoarsePoreBlocks,
                    adaptive.CoarseMaterialBlocks, adaptive.SampledNodes);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{{\"case\":\"{0}\",\"mode\":\"{1}\",\"input_triangles\":{2},\"output_triangles\":{3}," +
                    "\"build_seconds\":{4:R},\"load_build_export_seconds\":{5:R},\"peak_working_set_bytes\":{6},\"adaptive_sampling\":{7}}}",
                    args[0], args[1], host.FaceCount, mesh.Indices.Length / 3,
                    timer.Elapsed.TotalSeconds, total.Elapsed.TotalSeconds, process.PeakWorkingSet64, sampling));
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }
}

