using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    // Input is the welded, outward-oriented material boundary. Each positive
    // shell bounds a material body. Its directly contained negative shells bound
    // its cavities. A positive shell inside a cavity is a separate material body.
    internal sealed partial class MorphBodies
    {
        internal MeshData Mesh;
        internal int Before, After, Boundaries, Bridges;
        internal double RemovedVolume;
        RemovedPartition partition;
        MorphBodies beforeRepair;

        sealed class Shell
        {
            internal int Face, Owner, Sides;
            internal V3 Origin;
            internal double Volume, MaterialVolume;
        }

        static int Root(int[] parent, int face)
        {
            while (face != parent[face])
            {
                parent[face] = parent[parent[face]];
                face = parent[face];
            }
            return face;
        }

        static int[] LabelShells(MeshData mesh, CancellationToken token)
        {
            int faces = mesh.Indices.Length/3;
            var parent = new int[faces];
            var open = new Dictionary<long,int>(EdgeKeyComparer.Instance);
            for (int f = 0; f < faces; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                parent[f] = f;
                for (int j = 0; j < 3; j++)
                {
                    int a = mesh.Indices[3*f+j], b = mesh.Indices[3*f+(j+1)%3];
                    long edge = ((long)Math.Min(a,b)<<32)|(uint)Math.Max(a,b);
                    int neighbor;
                    if (open.TryGetValue(edge,out neighbor))
                    {
                        parent[Root(parent,f)] = Root(parent,neighbor);
                        open.Remove(edge);
                    }
                    else open.Add(edge,f);
                }
            }
            for (int f = 0; f < faces; f++) parent[f] = Root(parent,f);
            return parent;
        }

        static Dictionary<int,Shell> MeasureShells(MeshData mesh, int[] labels, GradingAxis axis, double left,
                                                   double right, bool connectedOnly, CancellationToken token)
        {
            var shells = new Dictionary<int,Shell>();
            for (int f = 0; f < labels.Length; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                int id = labels[f];
                V3 a = mesh.Vertices[mesh.Indices[3*f]], b = mesh.Vertices[mesh.Indices[3*f+1]],
                   c = mesh.Vertices[mesh.Indices[3*f+2]];
                Shell shell;
                if (!shells.TryGetValue(id,out shell))
                    shells.Add(id,shell = new Shell { Face=f, Owner=id, Origin=a });
                for (int j = 0; j < 3 && shell.Sides != 3; j++)
                {
                    double u = GradedProfile.Coordinate(mesh.Vertices[mesh.Indices[3*f+j]],axis);
                    // A retained material bridge must continue into both open plateaus.
                    // Merely touching a cutting plane contributes no plateau volume.
                    if (u < left || (!connectedOnly && u == left)) shell.Sides |= 1;
                    if (u > right || (!connectedOnly && u == right)) shell.Sides |= 2;
                }
                shell.Volume += V3.Dot(V3.Minus(a,shell.Origin),
                    V3.Cross(V3.Minus(b,shell.Origin),V3.Minus(c,shell.Origin)))/6;
            }
            foreach (Shell shell in shells.Values) shell.MaterialVolume = shell.Volume;
            return shells;
        }

        internal static MorphBodies Analyze(MeshData mesh, GradingAxis axis, double left, double right,
                                            bool connectedOnly, CancellationToken token, bool rememberPartition = false)
        {
            var result = new MorphBodies { Mesh = mesh };
            int[] labels = LabelShells(mesh,token);
            var shells = MeasureShells(mesh,labels,axis,left,right,connectedOnly,token);
            foreach (Shell shell in shells.Values)
            {
                if (shell.Volume > 0) result.Before++;
                if (shell.Sides == 3) result.Bridges++;
            }
            result.After = result.Before;
            result.Boundaries = shells.Count;
            if (!connectedOnly || result.Bridges == 0 || result.Before <= 1) return result;

            AssignCavities(mesh,labels,shells,token);
            Shell largest = null;
            foreach (Shell shell in shells.Values)
                if (shell.Volume > 0 && shell.Sides == 3 &&
                    (largest == null || shell.MaterialVolume > largest.MaterialVolume))
                    largest = shell;
            if (largest == null) { result.Bridges = 0; return result; }
            largest = ResolveTiedBridges(mesh,labels,shells,largest,token);
            result.After = 1;
            result.Boundaries = result.Bridges = 0;
            foreach (Shell shell in shells.Values)
            {
                if (shell.Owner == largest.Owner)
                {
                    result.Boundaries++;
                    if (shell.Sides == 3) result.Bridges++;
                }
                else if (shell.Volume > 0) result.RemovedVolume += shell.MaterialVolume;
            }
            result.Mesh = CopyFaces(mesh,labels,id => shells[id].Owner == largest.Owner,token);
            // Remember existing buffers only for a candidate that can become the output.
            // Derivative probes and rejected fits never build diagnostic island meshes.
            if (rememberPartition)
                result.partition = new RemovedPartition { Source=mesh, Labels=labels, Shells=shells, Retained=largest.Owner };
            return result;
        }

        static void AssignCavities(MeshData mesh, int[] labels, Dictionary<int,Shell> shells, CancellationToken token)
        {
            CavityTree tree = null;
            foreach (Shell cavity in shells.Values)
            {
                if (cavity.Volume >= 0) continue;
                if (tree == null) tree = new CavityTree(mesh,labels,token);
                // The innermost enclosing positive shell owns this cavity. A positive
                // island inside the cavity remains an independent body.
                Shell owner = null;
                foreach (int id in tree.Enclosing(cavity.Face))
                {
                    Shell shell = shells[id];
                    if (shell.Volume > 0 && (owner == null || shell.Volume < owner.Volume)) owner = shell;
                }
                if (owner == null) throw new ArgumentException("Не удалось определить тело, окружающее полость в готовой сетке.");
                cavity.Owner = owner.Owner;
                owner.MaterialVolume += cavity.Volume;
            }
        }

        internal void IncludeEarlierSelection(MorphBodies earlier)
        {
            if (earlier == null) return;
            // A retained-body calibration first filters the full candidate at these walls.
            // Final validation then works on that retained mesh. Keep both partitions if
            // validation repaired the retained mesh and a second selection took place.
            beforeRepair = earlier;
            Before += earlier.Before - earlier.After;
            RemovedVolume += earlier.RemovedVolume;
        }

        internal MorphRemovedBody[] DescribeRemoved(CancellationToken token)
        {
            if (Before == After) return MorphRemovedBody.Empty;
            var bodies = new List<MorphRemovedBody>(Before-After);
            for (MorphBodies selection = this; selection != null; selection = selection.beforeRepair)
                if (selection.partition != null) selection.partition.AppendTo(bodies,token);
            if (bodies.Count != Before-After) throw new InvalidOperationException("Неполная геометрия исключённых тел.");
            bodies.Sort((a,b) => {
                int rank = b.VolumeMm3.CompareTo(a.VolumeMm3);
                return rank != 0 ? rank : ComparePoints(a.LeastVertex,b.LeastVertex);
            });
            for (int i = 0; i < bodies.Count; i++) bodies[i].Id = i+1;
            return bodies.ToArray();
        }

        static int ComparePoints(V3 a, V3 b)
        {
            int order = a.X.CompareTo(b.X);
            if (order == 0) order = a.Y.CompareTo(b.Y);
            return order != 0 ? order : a.Z.CompareTo(b.Z);
        }

        static Shell ResolveTiedBridges(MeshData mesh,int[] labels,Dictionary<int,Shell> shells,Shell largest,CancellationToken token)
        {
            // A different face order can round equal integrals in opposite directions.
            // Re-evaluate close candidates in canonical order. The threshold triggers a
            // more accurate comparison, it never promotes a smaller measured body.
            HashSet<int> tied = null;
            foreach (Shell shell in shells.Values)
            {
                if (shell == largest || shell.Volume <= 0 || shell.Sides != 3 ||
                    largest.MaterialVolume-shell.MaterialVolume > 1e-12*Math.Max(largest.Volume,shell.Volume)) continue;
                if (tied == null) tied = new HashSet<int> {largest.Owner};
                tied.Add(shell.Owner);
            }
            if (tied == null) return largest;
            var builders = CollectBodies(mesh,labels,shells,tied.Contains,token);
            double bestVolume = double.NegativeInfinity;
            V3 bestAnchor = new V3();
            foreach (var pair in builders)
            {
                double volume = pair.Value.NetVolume(token);
                V3 anchor = pair.Value.LeastVertex;
                if (volume > bestVolume || (volume == bestVolume && ComparePoints(anchor,bestAnchor) < 0))
                {
                    bestVolume = volume;
                    bestAnchor = anchor;
                    largest = shells[pair.Key];
                }
            }
            return largest;
        }

        sealed class RemovedPartition
        {
            internal MeshData Source;
            internal int[] Labels;
            internal Dictionary<int,Shell> Shells;
            internal int Retained;

            internal void AppendTo(List<MorphRemovedBody> bodies, CancellationToken token)
            {
                var collectors = CollectBodies(Source,Labels,Shells,owner => owner != Retained,token);
                foreach (BodyBuilder builder in collectors.Values) bodies.Add(builder.Finish(token));
            }
        }

        static Dictionary<int,BodyBuilder> CollectBodies(MeshData mesh,int[] labels,Dictionary<int,Shell> shells,
                                                         Predicate<int> include,CancellationToken token)
        {
            var collectors = new Dictionary<int,BodyBuilder>();
            for (int f = 0; f < labels.Length; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                int owner = shells[labels[f]].Owner;
                if (!include(owner)) continue;
                BodyBuilder builder;
                if (!collectors.TryGetValue(owner,out builder)) collectors.Add(owner,builder=new BodyBuilder());
                for (int j = 0; j < 3; j++) builder.Add(mesh,mesh.Indices[3*f+j]);
            }
            return collectors;
        }

        sealed class BodyBuilder
        {
            readonly Dictionary<int,int> remap = new Dictionary<int,int>();
            readonly List<V3> points = new List<V3>();
            readonly List<int> indices = new List<int>();
            V3 minimum, maximum, least;
            internal V3 LeastVertex { get { return least; } }
            internal double NetVolume(CancellationToken token) { return StableVolume(points,indices,minimum,token); }

            internal void Add(MeshData source,int vertex)
            {
                int mapped;
                if (!remap.TryGetValue(vertex,out mapped))
                {
                    mapped = points.Count;
                    remap.Add(vertex,mapped);
                    V3 p = source.Vertices[vertex];
                    if (mapped == 0) minimum = maximum = least = p;
                    else
                    {
                        minimum = new V3(Math.Min(p.X,minimum.X),Math.Min(p.Y,minimum.Y),Math.Min(p.Z,minimum.Z));
                        maximum = new V3(Math.Max(p.X,maximum.X),Math.Max(p.Y,maximum.Y),Math.Max(p.Z,maximum.Z));
                        if (ComparePoints(p,least) < 0) least = p;
                    }
                    points.Add(p);
                }
                indices.Add(mapped);
            }

            internal MorphRemovedBody Finish(CancellationToken token)
            {
                // Reindex only. This preserves even the triangulation and winding of a cavity.
                var mesh = new MeshData {Vertices=points.ToArray(),Indices=indices.ToArray()};
                return new MorphRemovedBody {Mesh=mesh,VolumeMm3=NetVolume(token),
                    Minimum=minimum,Maximum=maximum,LeastVertex=least};
            }
        }

        static double StableVolume(List<V3> points,List<int> indices,V3 origin,CancellationToken token)
        {
            // Canonical cyclic order and summation order make the ranking independent of
            // STL facet numbering, including equal-volume pieces emitted in another order.
            var terms = new double[indices.Count/3];
            for (int f = 0; f < terms.Length; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                V3 a = points[indices[3*f]], b = points[indices[3*f+1]], c = points[indices[3*f+2]];
                if (ComparePoints(b,a) < 0 && ComparePoints(b,c) < 0)
                { V3 first = a; a = b; b = c; c = first; }
                else if (ComparePoints(c,a) < 0 && ComparePoints(c,b) < 0)
                { V3 first = a; a = c; c = b; b = first; }
                terms[f] = V3.Dot(V3.Minus(a,origin),V3.Cross(V3.Minus(b,origin),V3.Minus(c,origin)));
            }
            Array.Sort(terms);
            double sum = 0, compensation = 0;
            foreach (double term in terms)
            {
                double corrected = term-compensation;
                double next = sum+corrected;
                compensation = (next-sum)-corrected;
                sum = next;
            }
            return sum / 6;
        }

        internal static MeshData CopyFaces(MeshData mesh, int[] labels, Predicate<int> include, CancellationToken token)
        {
            int vertices = 0, indexCount = 0;
            // Preserve the first-use numbering, including on multi-shell bodies.
            var remap = new int[mesh.Vertices.Length];
            for (int f = 0; f < labels.Length; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                if (!include(labels[f])) continue;
                indexCount += 3;
                for (int j = 0; j < 3; j++)
                {
                    int old = mesh.Indices[3*f+j];
                    if (remap[old] == 0) remap[old] = ++vertices;
                }
            }
            var points = new V3[vertices];
            for (int i = 0; i < remap.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                if (remap[i] != 0) points[remap[i]-1] = mesh.Vertices[i];
            }
            var indices = new int[indexCount];
            int dest = 0;
            for (int f = 0; f < labels.Length; f++)
            {
                if ((f & 2047) == 0) token.ThrowIfCancellationRequested();
                if (!include(labels[f])) continue;
                for (int j = 0; j < 3; j++) indices[dest++] = remap[mesh.Indices[3*f+j]]-1;
            }
            return new MeshData { Vertices=points, Indices=indices, PendingSolidCheck=mesh.PendingSolidCheck,
                Refinement=mesh.Refinement };
        }

        sealed class CavityTree : TriangleTree
        {
            readonly int[] labels;
            readonly CancellationToken token;
            internal CavityTree(MeshData mesh,int[] labels,CancellationToken token) : base(mesh,token)
            {
                this.labels = labels;
                this.token = token;
            }
            internal HashSet<int> Enclosing(int face)
            {
                token.ThrowIfCancellationRequested();
                var odd = new HashSet<int>();
                Collect(root,centers[face],labels[face],odd);
                return odd;
            }
            void Collect(Node node,V3 point,int exclude,HashSet<int> odd)
            {
                if (node.Max.X <= point.X || point.Y < node.Min.Y || point.Y > node.Max.Y ||
                    point.Z < node.Min.Z || point.Z > node.Max.Z) return;
                if (node.Left != null)
                {
                    Collect(node.Left,point,exclude,odd);
                    Collect(node.Right,point,exclude,odd);
                    return;
                }
                for (int i = node.Start; i < node.End; i++)
                {
                    int f = order[i], id = labels[f];
                    if (id == exclude || !SolidDomain.CrossesPositiveX(Point(f,0),Point(f,1),Point(f,2),point)) continue;
                    if (!odd.Add(id)) odd.Remove(id);
                }
            }
        }
    }
}
