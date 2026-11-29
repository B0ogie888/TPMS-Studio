using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using TpmsStudio;

internal static class StlContainmentRegression
{
    // Integrate the material intervals cut by rays parallel to X. This measures the
    // exported triangles without using the generator's signed distances or grid nodes.
    sealed class RayGrid
    {
        readonly int side;
        readonly double firstY, firstZ, stepY, stepZ;
        public double Area { get { return stepY * stepZ; } }

        public RayGrid(Plate source, Plate child, int side, double offsetY, double offsetZ)
        {
            this.side = side;
            double minY = Math.Min(source.YMin, child.YMin), minZ = Math.Min(source.ZMin, child.ZMin);
            stepY = (Math.Max(source.YMax, child.YMax) - minY) / side;
            stepZ = (Math.Max(source.ZMax, child.ZMax) - minZ) / side;
            firstY = minY + offsetY * stepY;
            firstZ = minZ + offsetZ * stepZ;
        }

        static double Edge(V3 a, V3 b, double y, double z)
        {
            return (b.Y-a.Y)*(z-a.Z) - (b.Z-a.Z)*(y-a.Y);
        }

        static bool InsideEdge(double value, V3 a, V3 b)
        {
            // A shared edge belongs to exactly one projected triangle.
            return value > 0 || (value == 0 && (b.Z > a.Z || (b.Z == a.Z && b.Y < a.Y)));
        }

        public List<double>[] Trace(MeshData mesh)
        {
            var cuts = new List<double>[side * side];
            for (int i = 0; i < mesh.Indices.Length; i += 3)
            {
                V3 a = mesh.Vertices[mesh.Indices[i]], b = mesh.Vertices[mesh.Indices[i+1]], c = mesh.Vertices[mesh.Indices[i+2]];
                double area = Edge(a,b,c.Y,c.Z);
                if (area == 0) continue;
                if (area < 0) { V3 swap = b; b = c; c = swap; area = -area; }
                int y0 = Math.Max(0, (int)Math.Ceiling((Math.Min(a.Y,Math.Min(b.Y,c.Y))-firstY)/stepY));
                int y1 = Math.Min(side-1, (int)Math.Floor((Math.Max(a.Y,Math.Max(b.Y,c.Y))-firstY)/stepY));
                int z0 = Math.Max(0, (int)Math.Ceiling((Math.Min(a.Z,Math.Min(b.Z,c.Z))-firstZ)/stepZ));
                int z1 = Math.Min(side-1, (int)Math.Floor((Math.Max(a.Z,Math.Max(b.Z,c.Z))-firstZ)/stepZ));
                for (int row = z0; row <= z1; row++)
                {
                    double z = firstZ + row * stepZ;
                    for (int col = y0; col <= y1; col++)
                    {
                        double y = firstY + col * stepY;
                        double wa = Edge(b,c,y,z), wb = Edge(c,a,y,z), wc = Edge(a,b,y,z);
                        if (!InsideEdge(wa,b,c) || !InsideEdge(wb,c,a) || !InsideEdge(wc,a,b)) continue;
                        int ray = row * side + col;
                        if (cuts[ray] == null) cuts[ray] = new List<double>();
                        cuts[ray].Add(a.X + (wb*(b.X-a.X) + wc*(c.X-a.X))/area);
                    }
                }
            }
            foreach (var ray in cuts)
            {
                if (ray == null) continue;
                if ((ray.Count & 1) != 0) throw new InvalidDataException("An STL containment ray has an unpaired crossing.");
                ray.Sort();
            }
            return cuts;
        }
    }

    static void CheckGrid(Plate source, Plate child, MeshData parentMesh, MeshData childMesh,
        int side, double offsetY, double offsetZ, double expectedOutsideMm3)
    {
        var grid = new RayGrid(source, child, side, offsetY, offsetZ);
        var parentCuts = grid.Trace(parentMesh);
        var childCuts = grid.Trace(childMesh);
        double sampledVolume = 0, outsideVolume = 0;
        for (int row = 0; row < childCuts.Length; row++)
        {
            var segments = childCuts[row];
            if (segments == null) continue;
            var parent = parentCuts[row];
            int start = 0;
            for (int k = 0; k < segments.Count; k += 2)
            {
                double a = segments[k], b = segments[k+1], inside = 0;
                if (parent != null)
                {
                    while (start < parent.Count && parent[start+1] <= a) start += 2;
                    for (int j = start; j < parent.Count && parent[j] < b; j += 2)
                        inside += Math.Min(b,parent[j+1])-Math.Max(a,parent[j]);
                }
                sampledVolume += (b-a) * grid.Area;
                outsideVolume += Math.Max(0,b-a-inside) * grid.Area;
            }
        }
        if (Math.Abs(sampledVolume-child.VolumeMm3) > .015 * child.VolumeMm3)
            throw new InvalidDataException("Containment quadrature disagrees with the closed STL material volume by more than 1.5%.");
        double outsidePercent = 100 * outsideVolume / sampledVolume;
        string measured = String.Format(CultureInfo.InvariantCulture,
            "STL containment, {0} x {0} rays: {1:G9} mm3 outside ({2:G6}% of {3:F4} mm3).",
            side, outsideVolume, outsidePercent, sampledVolume);
        if (Math.Abs(outsideVolume - expectedOutsideMm3) > 1e-7)
            throw new InvalidDataException(measured + String.Format(CultureInfo.InvariantCulture,
                " Expected {0} mm3, absolute tolerance 1e-7 mm3.", expectedOutsideMm3));
        Console.WriteLine(measured);
    }

    static Plate CalibrationBox(double minX)
    {
        return Plate.FromOutline(new[] { new V3(minX,0,0), new V3(minX+2,0,0),
            new V3(minX+2,2,0), new V3(minX,2,0) },0,.5);
    }

    public static void Check(Plate source, Plate reopened)
    {
        // Two boxes overlap by exactly 1 mm of their 2 mm length; the remaining 1 mm3 must be detected.
        var a = CalibrationBox(0);
        var b = CalibrationBox(1);
        CheckGrid(a, b, a.BoundaryMesh, b.BoundaryMesh, 17, .2, .7, 1);
        var parentMesh = source.BoundaryMesh;
        var childMesh = reopened.BoundaryMesh;
        // Offset both grids away from lattice planes and shared source vertices.
        CheckGrid(source, reopened, parentMesh, childMesh, 127, .38196601125, .70710678118, 0);
        CheckGrid(source, reopened, parentMesh, childMesh, 251, .61803398875, .29289321882, 0);
    }
}
