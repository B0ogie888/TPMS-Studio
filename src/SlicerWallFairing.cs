using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    // The horizontal retraction keeps the build plane and end caps at their original
    // height. The two free-wall passes restore the material lost at the envelope
    // and smooth short-wavelength changes in the sections seen by the slicer.
    internal sealed class SlicerWallFairing
    {
        const double SideBand = .05, Retraction = .024;
        const double FreeWallLimit = .03, FairingRadius = .22;
        // Fraction of the weighted neighbor displacement along the surface normal,
        // shared by all structure families. The tangential component is discarded.
        const double FairingStrength = .57;
        readonly MeshData input;
        readonly int[] faces, topology;
        readonly SlicerEnvelope envelope, sides;
        readonly CancellationToken cancel;

        internal static MeshData Prepare(MeshData source, Spec region, Plate host, CancellationToken token)
        {
            if (region == null && host == null) return source;
            return new SlicerWallFairing(source, host == null ? Box(region) : host.BoundaryMesh, token).Run();
        }

        static MeshData Box(Spec region)
        {
            double x0 = region.XMin, y0 = region.YMin, z0 = region.ZMin;
            double x1 = region.XMax, y1 = region.YMax, z1 = region.ZMax;
            var corners = new[] { new V3(x0,y0,z0), new V3(x1,y0,z0), new V3(x1,y1,z0), new V3(x0,y1,z0),
                new V3(x0,y0,z1), new V3(x1,y0,z1), new V3(x1,y1,z1), new V3(x0,y1,z1) };
            return new MeshData { Vertices = corners, Indices = new[] { 0,2,1, 0,3,2, 4,5,6, 4,6,7,
                0,1,5, 0,5,4, 1,2,6, 1,6,5, 2,3,7, 2,7,6, 3,0,4, 3,4,7 } };
        }

        SlicerWallFairing(MeshData source, MeshData boundary, CancellationToken token)
        {
            input = source;
            faces = input.Indices;
            cancel = token;
            topology = Plate.InspectOutput(input, token, null).ShellEulerNumbers(token);
            envelope = new SlicerEnvelope(boundary, token);
            var lateral = new List<int>();
            for (int i = 0; i < boundary.Indices.Length; i += 3)
            {
                if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                int a = boundary.Indices[i], b = boundary.Indices[i + 1], c = boundary.Indices[i + 2];
                V3 normal = Normal(boundary.Vertices[a], boundary.Vertices[b], boundary.Vertices[c]);
                if (Math.Abs(normal.Z) >= .999 * Length(normal)) continue;
                lateral.Add(a);
                lateral.Add(b);
                lateral.Add(c);
            }
            if (lateral.Count != 0)
                sides = new SlicerEnvelope(new MeshData { Vertices = boundary.Vertices, Indices = lateral.ToArray() }, token);
        }

        internal static V3 Add(V3 a, V3 b, double t)
        {
            return new V3(a.X + t * b.X, a.Y + t * b.Y, a.Z + t * b.Z);
        }
        internal static double Length(V3 v) { return Math.Sqrt(V3.Dot(v, v)); }
        internal static V3 Normal(V3 a, V3 b, V3 c) { return V3.Cross(V3.Minus(b, a), V3.Minus(c, a)); }
        static double Smooth(double t) { t = Math.Max(0, Math.Min(1, t)); return t * t * (3 - 2 * t); }
        static V3 Stl(V3 p) { return new V3((float)p.X, (float)p.Y, (float)p.Z); }

        MeshData Run()
        {
            if (sides == null) return input;
            V3[] start = input.Vertices;
            var retracted = (V3[])start.Clone();
            for (int v = 0; v < start.Length; v++)
            {
                if ((v & 1023) == 0) cancel.ThrowIfCancellationRequested();
                V3 normal;
                double d = sides.NearbyNormal(start[v], SideBand, out normal);
                if (d >= SideBand) continue;
                normal.Z = 0;
                retracted[v] = Stl(Add(start[v], normal, -Retraction * Smooth(1 - d / SideBand)));
            }
            retracted = Verify(start, retracted, SideBand);
            V3[] full = RestoreVolume(start, retracted);
            return new MeshData { Vertices = FairFreeWall(full), Indices = faces };
        }

        double Volume(V3[] p) { return Porosity.MeshVolumeMm3(new MeshData { Vertices = p, Indices = faces }, cancel); }

        V3[] Normals(V3[] p, out double[] magnitude)
        {
            var normals = new V3[p.Length];
            magnitude = new double[p.Length];
            for (int i = 0; i < faces.Length; i += 3)
            {
                if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                V3 area = Normal(p[faces[i]], p[faces[i + 1]], p[faces[i + 2]]);
                for (int k = i; k < i + 3; k++) normals[faces[k]] = Add(normals[faces[k]], area, 1);
            }
            for (int v = 0; v < p.Length; v++)
            {
                magnitude[v] = Length(normals[v]);
                if (magnitude[v] > 0) normals[v] = Add(new V3(), normals[v], 1 / magnitude[v]);
            }
            return normals;
        }

        V3[] RestoreVolume(V3[] start, V3[] p)
        {
            double lost = Volume(start) - Volume(p);
            if (lost <= 0) return p;
            double[] area;
            V3[] normals = Normals(p, out area);
            var weight = new double[p.Length];
            double derivative = 0;
            for (int v = 0; v < p.Length; v++)
            {
                if ((v & 1023) == 0) cancel.ThrowIfCancellationRequested();
                weight[v] = Smooth((envelope.UnsignedDistance(p[v]) - .4) / .8);
                // Each oriented triangle contributes one third of its area to each vertex.
                derivative += area[v] * weight[v] / 6;
            }
            if (!(derivative > 0)) return p;
            double shift = Math.Min(FreeWallLimit, lost / derivative);
            var result = new V3[p.Length];
            for (int v = 0; v < p.Length; v++) result[v] = Stl(Add(p[v], normals[v], weight[v] * shift));
            return Verify(p, result, SideBand);
        }

        V3[] FairFreeWall(V3[] p)
        {
            double[] area;
            V3[] normal = Normals(p, out area);
            var total = new double[p.Length];
            var vector = new V3[p.Length];
            int shortEdges = 0;
            // Each outgoing edge appears once on a closed, oriented surface.
            for (int i = 0; i < faces.Length; i += 3)
            {
                if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                for (int k = 0; k < 3; k++)
                {
                    int a = faces[i + k], b = faces[i + (k + 1) % 3];
                    V3 edge = V3.Minus(p[b], p[a]);
                    double lengthSquared = V3.Dot(edge, edge);
                    if (lengthSquared < StlForSlicer.ShortEdgeMm * StlForSlicer.ShortEdgeMm) shortEdges++;
                    double weight = Math.Exp(-lengthSquared / (2 * FairingRadius * FairingRadius));
                    vector[a] = Add(vector[a], edge, weight);
                    total[a] += weight;
                }
            }
            var ramp = new double[p.Length];
            var step = new double[p.Length];
            // Retained short edges mark patches where contraction would alter a fold.
            // Limit the smoothing budget as their share of the surface mesh increases.
            double strength = (1 - (double)shortEdges / faces.Length) * FairingStrength;
            double weightedStep = 0, sum = 0;
            for (int v = 0; v < p.Length; v++)
            {
                if ((v & 1023) == 0) cancel.ThrowIfCancellationRequested();
                if (!(total[v] > 0)) continue;
                ramp[v] = Smooth((envelope.UnsignedDistance(p[v]) - .015) / .5);
                double displacement = strength * V3.Dot(vector[v], normal[v]) / total[v];
                step[v] = Math.Max(-FreeWallLimit, Math.Min(FreeWallLimit, displacement));
                double w = area[v] * ramp[v];
                weightedStep += w * step[v];
                sum += w;
            }
            if (!(sum > 0)) return p;
            double mean = weightedStep / sum;
            var result = new V3[p.Length];
            for (int v = 0; v < p.Length; v++)
                result[v] = Stl(Add(p[v], normal[v], ramp[v] * (step[v] - mean)));
            return Verify(p, result, .06);
        }

        static bool Same(V3 a, V3 b) { return a.X == b.X && a.Y == b.Y && a.Z == b.Z; }

        V3[] Verify(V3[] previous, V3[] candidate, double radius)
        {
            SlicerEnvelope vertexIndex = null;
            var sweep = new SlicerEnvelope.Sweep();
            for (int iteration = 0; iteration < 12; iteration++)
            {
                var conflicts = new HashSet<int>();
                for (int i = 0; i < faces.Length; i += 3)
                {
                    if ((i & 8191) == 0) cancel.ThrowIfCancellationRequested();
                    int a = faces[i], b = faces[i + 1], c = faces[i + 2];
                    if (Same(previous[a], candidate[a]) && Same(previous[b], candidate[b]) &&
                        Same(previous[c], candidate[c])) continue;
                    V3 before = Normal(previous[a], previous[b], previous[c]);
                    V3 after = Normal(candidate[a], candidate[b], candidate[c]);
                    if (V3.Dot(before, after) <= 0 ||
                        !envelope.ContainsSweep(sweep, previous[a], previous[b], previous[c],
                            candidate[a], candidate[b], candidate[c])) conflicts.Add(i / 3);
                }
                try
                {
                    var result = new MeshData { Vertices = candidate, Indices = faces };
                    SolidDomain solid = Plate.InspectOutput(result, cancel, conflicts);
                    if (!topology.SequenceEqual(solid.ShellEulerNumbers(cancel))) return previous;
                }
                catch (InvalidDataException) { return previous; }
                if (conflicts.Count == 0) return candidate;
                var points = new HashSet<int>();
                foreach (int face in conflicts)
                    for (int k = 3 * face; k < 3 * face + 3; k++) points.Add(faces[k]);
                // Restore the small neighborhood too: an adjacent sliver can otherwise inherit
                // a crossing when just the two reported triangles return to their original positions.
                if (vertexIndex == null)
                    vertexIndex = new SlicerEnvelope(new MeshData { Vertices = previous, Indices = faces }, cancel);
                foreach (int v in points)
                    vertexIndex.RestoreNearby(previous[v], radius, candidate);
            }
            return previous;
        }
    }

    internal sealed class SlicerEnvelope : TriangleTree
    {
        internal SlicerEnvelope(MeshData mesh, CancellationToken token) : base(mesh, token) { }

        internal void RestoreNearby(V3 p, double radius, V3[] result)
        {
            RestoreNearby(root, p, radius * radius, result);
        }

        void RestoreNearby(Node n, V3 p, double square, V3[] result)
        {
            if (BoxDistance(n, p) > square) return;
            if (n.Left != null)
            {
                RestoreNearby(n.Left, p, square, result);
                RestoreNearby(n.Right, p, square, result);
                return;
            }
            for (int i = n.Start; i < n.End; i++)
                for (int k = 0; k < 3; k++)
                {
                    int v = mesh.Indices[3 * order[i] + k];
                    V3 delta = V3.Minus(mesh.Vertices[v], p);
                    if (V3.Dot(delta, delta) <= square) result[v] = mesh.Vertices[v];
                }
        }

        internal sealed class Sweep
        {
            internal readonly V3[] Points = new V3[6], Boundary = new V3[3];
            internal V3 Low, High;

            internal bool OutsideBox(V3 low, V3 high)
            {
                return low.X > High.X || low.Y > High.Y || low.Z > High.Z ||
                    high.X < Low.X || high.Y < Low.Y || high.Z < Low.Z;
            }

            // A moving facet lies inside the convex hull of its six endpoints. A
            // separating plane proves that no point of that hull can touch this
            // host facet. Keep contact on the material side, including planar caps.
            internal bool Avoids(V3 a, V3 b, V3 c)
            {
                if (OutsideBox(Min(a, Min(b, c)), Max(a, Max(b, c)))) return true;
                Boundary[0] = a; Boundary[1] = b; Boundary[2] = c;
                V3 normal = SlicerWallFairing.Normal(a, b, c);
                bool inside = true, apart = true;
                foreach (V3 p in Points)
                {
                    double h = V3.Dot(normal, V3.Minus(p, a));
                    if (h > 0) inside = false;
                    if (h <= 0) apart = false;
                }
                if (inside || apart) return true;
                for (int i = 0; i < Points.Length; i++)
                    for (int j = i + 1; j < Points.Length; j++)
                    {
                        V3 edge = V3.Minus(Points[j], Points[i]);
                        for (int k = j + 1; k < Points.Length; k++)
                            if (Separates(V3.Cross(edge, V3.Minus(Points[k], Points[i])))) return true;
                        for (int k = 0; k < 3; k++)
                            if (Separates(V3.Cross(edge, V3.Minus(Boundary[(k + 1) % 3], Boundary[k])))) return true;
                    }
                return false;
            }

            bool Separates(V3 axis)
            {
                double low = 0, high = 0;
                foreach (V3 p in Points)
                {
                    double t = V3.Dot(axis, V3.Minus(p, Points[0]));
                    low = Math.Min(low, t);
                    high = Math.Max(high, t);
                }
                bool below = true, above = true;
                foreach (V3 p in Boundary)
                {
                    double t = V3.Dot(axis, V3.Minus(p, Points[0]));
                    if (t >= low) below = false;
                    if (t <= high) above = false;
                }
                return above || below;
            }
        }

        internal bool ContainsSweep(Sweep sweep, V3 a, V3 b, V3 c, V3 nextA, V3 nextB, V3 nextC)
        {
            V3[] p = sweep.Points;
            p[0] = a; p[1] = b; p[2] = c; p[3] = nextA; p[4] = nextB; p[5] = nextC;
            sweep.Low = sweep.High = a;
            for (int i = 1; i < p.Length; i++)
            {
                sweep.Low = Min(sweep.Low, p[i]);
                sweep.High = Max(sweep.High, p[i]);
            }
            return AvoidsBoundary(root, sweep);
        }

        bool AvoidsBoundary(Node n, Sweep sweep)
        {
            if (sweep.OutsideBox(n.Min, n.Max)) return true;
            if (n.Left != null) return AvoidsBoundary(n.Left, sweep) && AvoidsBoundary(n.Right, sweep);
            for (int i = n.Start; i < n.End; i++)
            {
                int f = order[i];
                if (!sweep.Avoids(Point(f, 0), Point(f, 1), Point(f, 2))) return false;
            }
            return true;
        }

        internal double NearbyNormal(V3 point, double radius, out V3 normal)
        {
            double square = radius * radius;
            int face = -1;
            Find(root, point, ref square, ref face);
            normal = new V3();
            if (face >= 0)
            {
                normal = SlicerWallFairing.Normal(Point(face, 0), Point(face, 1), Point(face, 2));
                normal = SlicerWallFairing.Add(new V3(), normal, 1 / SlicerWallFairing.Length(normal));
            }
            return Math.Sqrt(square);
        }

        void Find(Node n, V3 p, ref double best, ref int face)
        {
            if (BoxDistance(n, p) > best) return;
            if (n.Left != null)
            {
                Find(n.Left, p, ref best, ref face);
                Find(n.Right, p, ref best, ref face);
                return;
            }
            for (int i = n.Start; i < n.End; i++)
            {
                int id = order[i];
                double d = TriangleDistance(Point(id, 0), Point(id, 1), Point(id, 2), p);
                if (d < best || (d == best && id < face)) { best = d; face = id; }
            }
        }
    }
}
