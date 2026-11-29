using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using TpmsStudio;

internal static class StlRegression
{
    private sealed class EdgeUse
    {
        public int Count, Balance;
        public int FirstFace;
    }

    private static int Component(int[] parents, int face)
    {
        while (face != parents[face])
        {
            parents[face] = parents[parents[face]];
            face = parents[face];
        }
        return face;
    }

    private static void AddEdge(Dictionary<Tuple<int, int>, EdgeUse> edges, int from, int to, int face, int[] parents)
    {
        var key = Tuple.Create(Math.Min(from, to), Math.Max(from, to));
        EdgeUse use;
        if (!edges.TryGetValue(key, out use))
        {
            use = new EdgeUse { FirstFace = face };
            edges.Add(key, use);
        }
        else if (parents != null)
            parents[Component(parents, face)] = Component(parents, use.FirstFace);
        use.Count++;
        use.Balance += from < to ? 1 : -1;
    }

    private static V3 ReadVector(BinaryReader input)
    {
        return new V3(input.ReadSingle(), input.ReadSingle(), input.ReadSingle());
    }

    private static bool InRange(double value, double min, double max)
    {
        return (float)min <= value && value <= (float)max;
    }

    internal static double VerifyExport(MeshData mesh, Spec spec, string path, bool requireConnected = false)
    {
        Geometry.WriteStl(mesh, path);
        var vertices = new Dictionary<Tuple<double, double, double>, int>();
        var edges = new Dictionary<Tuple<int, int>, EdgeUse>();
        var p = new V3[3];
        var ids = new int[3];
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            input.ReadBytes(80);
            uint count = input.ReadUInt32();
            if (count == 0 || count != mesh.Indices.Length / 3 || input.BaseStream.Length != 84L + 50L * count)
                throw new InvalidDataException("Invalid binary STL triangle count or length.");
            int[] parents = requireConnected ? new int[count] : null;
            double volumeMm3 = 0;
            for (int triangle = 0; triangle < count; triangle++)
            {
                if (parents != null) parents[triangle] = triangle;
                V3 normal = ReadVector(input);
                for (int corner = 0; corner < 3; corner++)
                {
                    V3 v = p[corner] = ReadVector(input);
                    if (!InRange(v.X, spec.XMin, spec.XMax) || !InRange(v.Y, spec.YMin, spec.YMax) ||
                        !InRange(v.Z, spec.ZMin, spec.ZMax))
                        throw new InvalidDataException("Vertex outside specimen bounds.");
                    // Weld using only the coordinates the STL reader actually receives.
                    var key = Tuple.Create(v.X, v.Y, v.Z);
                    if (!vertices.TryGetValue(key, out ids[corner]))
                    {
                        ids[corner] = vertices.Count;
                        vertices.Add(key, ids[corner]);
                    }
                }
                input.ReadUInt16();
                V3 geometricNormal = V3.Cross(V3.Minus(p[1], p[0]), V3.Minus(p[2], p[0]));
                // Divergence theorem with F=(0,0,z-zMin). Integrate over the actual STL triangles.
                double centroidHeight = ((p[0].Z-spec.ZMin) + (p[1].Z-spec.ZMin) + (p[2].Z-spec.ZMin)) / 3;
                volumeMm3 += 0.5 * geometricNormal.Z * centroidHeight;
                if (!(V3.Dot(normal, geometricNormal) > 0) || Math.Abs(V3.Dot(normal, normal) - 1) > 1e-5)
                    throw new InvalidDataException("Degenerate face or invalid normal at triangle " + triangle);
                for (int corner = 0; corner < 3; corner++)
                    AddEdge(edges, ids[corner], ids[(corner + 1) % 3], triangle, parents);
            }
            foreach (var edge in edges)
                if (edge.Value.Count != 2 || edge.Value.Balance != 0)
                    throw new InvalidDataException("Open, nonmanifold, or inconsistently wound edge " + edge.Key);
            if (parents != null)
                for (int i = 1; i < parents.Length; i++)
                    if (Component(parents, i) != Component(parents, 0))
                        throw new InvalidDataException("An isolated surface component was found in the exported coupon.");
            Console.WriteLine("{0}: passed ({1} triangles).", spec.Kind, count);
            return volumeMm3;
        }
    }

    private static int Main(string[] args)
    {
        try
        {
            // At this offset the float encoding used to merge nearby vertices of the Diamond surface.
            var shifted = new Spec { Kind = SurfaceKind.Diamond, XMin = 972, XMax = 984, YMin = -953, YMax = -941,
                ZMin = -5, ZMax = -1, Period = 5.5, Thickness = 0.8, Samples = 16 };
            var initial = new Spec { Kind = SurfaceKind.Gyroid, XMax = 32, YMax = 24, ZMax = 8,
                Period = 8, Thickness = 1, Samples = 16 };
            VerifyExport(Geometry.Build(shifted, CancellationToken.None), shifted, args[0]);
            VerifyExport(Geometry.Build(initial, CancellationToken.None), initial, args[0]);
            PlateRegression.Run(args[0]);
            PorosityRegression.Run(args[0], args[1]);
            SolidIntersectionRegression.Run();
            string sleevePath = Path.Combine(Path.GetDirectoryName(args[1]), "tapered-sleeve.stl");
            FamilyComparisonRegression.Run(args[0], sleevePath, args[1]);
            SolidRegression.Run(args[0], sleevePath);
            SurfaceRegression.Run(args[0], sleevePath);
            GradedRegression.Run(args[0], sleevePath);
            MorphRegression.Run(args[0], sleevePath);
            MorphClearanceRegression.Run();
            MorphBandBridgeRegression.Run();
            PoreRouteRegression.Run();
            LocalRefinementRegression.Run(args[0],args[1]);
            DepthRegression.Run(args[0], sleevePath);
            LargeStlRegression.Run(Path.Combine(Path.GetDirectoryName(sleevePath),"gyroid-surface-depth.stl"),args[0]);
            ProjectRegression.Run(args[0]);
            CatalogRegression.Run();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}
