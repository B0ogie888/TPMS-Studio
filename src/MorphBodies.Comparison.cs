using System;
using System.Collections.Generic;
using System.Threading;

namespace TpmsStudio
{
    internal sealed partial class MorphBodies
    {
        // Keep only a face-to-body map for multi-body comparisons. The UI extracts
        // a selected mesh on demand, sharing the original triangles until then.
        internal static int[] RankMaterialBodies(MeshData mesh, CancellationToken token, out double[] volumes)
        {
            token.ThrowIfCancellationRequested();
            var labels = LabelShells(mesh,token);
            var shells = MeasureShells(mesh,labels,GradingAxis.Z,double.PositiveInfinity,double.NegativeInfinity,false,token);
            var bodies = new List<Shell>();
            foreach (Shell shell in shells.Values)
            {
                if (shell.Volume > 0) bodies.Add(shell);
                if (shell.Volume == 0) throw new ArgumentException("В сетке обнаружена оболочка с нулевым объёмом.");
            }
            if (bodies.Count == 0) throw new ArgumentException("В сетке нет связного тела материала.");
            if (bodies.Count == 1)
            {
                volumes = new[] { Porosity.MeshVolumeMm3(mesh,token) };
                return null;
            }

            AssignCavities(mesh,labels,shells,token);
            bodies.Sort((a,b) => b.MaterialVolume.CompareTo(a.MaterialVolume));
            var tied = new HashSet<int>();
            for (int i=1; i<bodies.Count; i++)
            {
                var a = bodies[i-1];
                var b = bodies[i];
                if (a.MaterialVolume-b.MaterialVolume > 1e-12*Math.Max(a.Volume,b.Volume)) continue;
                tied.Add(a.Owner);
                tied.Add(b.Owner);
            }
            if (tied.Count > 0)
            {
                // Equal-volume bodies keep the same order even after STL face reordering.
                var close = CollectBodies(mesh,labels,shells,tied.Contains,token);
                foreach (var pair in close)
                {
                    Shell shell = shells[pair.Key];
                    shell.MaterialVolume = pair.Value.NetVolume(token);
                    shell.Origin = pair.Value.LeastVertex;
                }
                bodies.Sort((a,b) => {
                    int order = b.MaterialVolume.CompareTo(a.MaterialVolume);
                    return order != 0 ? order : ComparePoints(a.Origin,b.Origin);
                });
            }
            var rank = new Dictionary<int,int>();
            volumes = new double[bodies.Count];
            for (int i=0; i<bodies.Count; i++)
            {
                rank.Add(bodies[i].Owner,i+1);
                volumes[i] = bodies[i].MaterialVolume;
            }
            for (int i=0; i<labels.Length; i++)
            {
                if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                labels[i] = rank[shells[labels[i]].Owner];
            }
            return labels;
        }
    }
}
