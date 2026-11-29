using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using TpmsStudio;

internal static class SolidIntersectionRegression
{
    static MeshData Octahedron(double x, double y, double z, double r)
    {
        var vertices = new[] { new V3(x + r, y, z), new V3(x - r, y, z), new V3(x, y + r, z),
                               new V3(x, y - r, z), new V3(x, y, z + r), new V3(x, y, z - r) };
        int[] ring = { 0, 2, 1, 3 };
        var faces = new List<int>();
        for (int i = 0; i < ring.Length; i++)
        {
            int a = ring[i], b = ring[(i + 1) % ring.Length];
            faces.AddRange(new[] { a, b, 4, b, a, 5 });
        }
        return new MeshData { Vertices = vertices, Indices = faces.ToArray() };
    }

    static MeshData Combine(params MeshData[] shells)
    {
        var vertices = new List<V3>();
        var indices = new List<int>();
        foreach (var shell in shells)
        {
            int offset = vertices.Count;
            vertices.AddRange(shell.Vertices);
            foreach (int index in shell.Indices)
                indices.Add(index + offset);
        }
        return new MeshData { Vertices = vertices.ToArray(), Indices = indices.ToArray() };
    }

    static void RejectIntersection(MeshData mesh)
    {
        try
        {
            Plate.FromMesh(mesh);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new Exception("Intersecting or touching STL shells were accepted.");
    }

    static void CheckWeldTopology()
    {
        var token = CancellationToken.None;
        var split = Octahedron(0, 0, 0, 1);
        int originalVertex = split.Indices[0], copy = split.Vertices.Length;
        Array.Resize(ref split.Vertices, copy + 1);
        split.Vertices[copy] = split.Vertices[originalVertex];
        split.Indices[0] = copy;
        if (!SolidMeshPrecision.TryWeld(ref split, token) || split.Vertices.Length != 6)
            throw new Exception("A split vertex in a closed shell did not weld.");

        var open = Octahedron(0, 0, 0, 1);
        Array.Resize(ref open.Indices, open.Indices.Length - 3);
        var reversed = Octahedron(0, 0, 0, 1);
        int temp = reversed.Indices[0];
        reversed.Indices[0] = reversed.Indices[1];
        reversed.Indices[1] = temp;
        var repeated = Combine(Octahedron(0, 0, 0, 1), Octahedron(0, 0, 0, 1));
        var pinch = Combine(Octahedron(0, 0, 0, 1), Octahedron(2, 0, 0, 1));
        if (SolidMeshPrecision.TryWeld(ref open, token) || SolidMeshPrecision.TryWeld(ref reversed, token) ||
            SolidMeshPrecision.TryWeld(ref repeated, token) || SolidMeshPrecision.TryWeld(ref pinch, token))
            throw new Exception("Welding accepted an open edge, invalid edge incidence or a pinched vertex.");
    }

    static void CheckImportedMeshOwnership()
    {
        var input = Octahedron(0, 0, 0, 2);
        var plate = Plate.FromMesh(input);
        var before = plate.BoundaryMesh;
        Array.Clear(input.Vertices, 0, input.Vertices.Length);
        Array.Clear(input.Indices, 0, input.Indices.Length);
        var after = plate.BoundaryMesh;
        if (!before.Vertices.SequenceEqual(after.Vertices) || !before.Indices.SequenceEqual(after.Indices))
            throw new Exception("Changing the caller's mesh changed the imported plate.");
    }

    public static void Run()
    {
        CheckWeldTopology();
        CheckImportedMeshOwnership();
        RejectIntersection(Combine(Octahedron(-1, 0, 0, 2.2), Octahedron(1, 0, 0, 2.2)));
        // One entire triangular face lies inside a face of its neighbour, without shared vertices.
        RejectIntersection(Combine(Octahedron(0, 0, 0, 2), Octahedron(1, 1, 1, 1)));
        var folded = Octahedron(0, 0, 0, 2);
        folded.Vertices[4] = new V3(1.8, 0.5, -0.5);
        RejectIntersection(folded);
        // Overlapping bounding boxes alone must not reject disjoint shells.
        var disjoint = Plate.FromMesh(Combine(Octahedron(0, 0, 0, 2), Octahedron(1.1, 1.1, 1.1, 1)));
        if (Math.Abs(disjoint.VolumeMm3 - 12) > 1e-8)
            throw new Exception("Disjoint volumes changed.");
        // Three nested closed shells use alternate material / cavity / material.
        var nested =
            Plate.FromMesh(Combine(Octahedron(0, 0, 0, 4), Octahedron(0, 0, 0, 2.5), Octahedron(0, 0, 0, 1)));
        double expected = 4.0 / 3 * (64 - 15.625 + 1);
        if (Math.Abs(nested.VolumeMm3 - expected) > 1e-8)
            throw new Exception("Nested shell volume changed.");

        var body = Plate.FromMesh(Combine(Octahedron(0, 0, 0, 3), Octahedron(6.12, -0.12, 0, 0.03),
                                         Octahedron(.12, -.12, .10, .03)));
        var spec = new Spec { Kind = SurfaceKind.Gyroid, XMin = body.XMin, XMax = body.XMax, YMin = body.YMin,
                              YMax = body.YMax,          ZMin = body.ZMin, ZMax = body.ZMax, Period = 6,
                              Thickness = 0.85,          Samples = 12 };
        var built = Plate.FromMesh(Geometry.Build(spec, body, CancellationToken.None));
        if (!built.Solid.Contains(new V3(6.12,-.12,0)) || built.Solid.Contains(new V3(6.20,-.12,0)))
            throw new Exception("Clipping omitted or enlarged the isolated sub-grid component.");
        if (built.Solid.Contains(new V3(.12,-.12,.10)) || !built.Solid.Contains(new V3(.18,-.12,.10)))
            throw new Exception("Clipping filled or enlarged the sub-grid cavity.");
        Console.WriteLine("STL intersections, touching, nested shells, sub-grid material and cavity: passed.");
    }
}
