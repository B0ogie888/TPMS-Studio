using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace TpmsStudio
{
    internal sealed partial class SolidDomain
    {
        // An isolated solid or a cavity between grid planes needs samples on both sides
        // of its boundary. Keep the original grid and insert planes around its bounds.
        internal void RefineSmallShells(ref double[] xs, ref double[] ys, ref double[] zs, int cellLimit,
                                        CancellationToken token)
        {
            var unresolved = new List<int>();
            foreach (var shell in shellBounds)
            {
                token.ThrowIfCancellationRequested();
                if (!GridSeesShell(shell.Key, shell.Value, xs, ys, zs, token))
                    unresolved.Add(shell.Key);
            }
            if (unresolved.Count == 0) return;

            // Resolve shells in geometric order so merged near-coincident planes do not depend
            // on the order in which the STL writer visited disconnected components.
            int[] shells = unresolved.OrderBy(i => shellBounds[i].Min.X)
                .ThenBy(i => shellBounds[i].Min.Y).ThenBy(i => shellBounds[i].Min.Z)
                .ThenBy(i => shellBounds[i].Max.X).ThenBy(i => shellBounds[i].Max.Y)
                .ThenBy(i => shellBounds[i].Max.Z).ToArray();
            if (TryRefine(shells, ShellOffsets, cellLimit, ref xs, ref ys, ref zs, token)) return;
            if (TryRefine(shells, InnerShellOffsets, cellLimit, ref xs, ref ys, ref zs, token)) return;
            throw new ArgumentException("Для мелких отдельных оболочек STL нужны дополнительные узлы. " +
                "Сетка превышает лимит ячеек (" + cellLimit + "). Увеличьте период или снизьте детализацию.");
        }

        // Preserve the five-plane refinement whenever it fits. Under pressure keep three
        // interior planes per axis; the surrounding original grid still brackets the shell.
        // Accept either grid only after checking every unresolved shell on the complete grid.
        bool TryRefine(int[] shells, double[] offsets, int cellLimit,
                       ref double[] xs, ref double[] ys, ref double[] zs, CancellationToken token)
        {
            var x = new SortedSet<double>(xs);
            var y = new SortedSet<double>(ys);
            var z = new SortedSet<double>(zs);
            foreach (int id in shells)
            {
                token.ThrowIfCancellationRequested();
                Bounds b = shellBounds[id];
                AddShellPlanes(x, b.Min.X, b.Max.X, offsets);
                AddShellPlanes(y, b.Min.Y, b.Max.Y, offsets);
                AddShellPlanes(z, b.Min.Z, b.Max.Z, offsets);
                if ((long)(x.Count-1) * (y.Count-1) * (z.Count-1) > cellLimit) return false;
            }
            double[] refinedX = x.ToArray(), refinedY = y.ToArray(), refinedZ = z.ToArray();
            foreach (int id in shells)
                if (!GridSeesShell(id, shellBounds[id], refinedX, refinedY, refinedZ, token))
                    throw new ArgumentException("Дополнительные узлы не разрешают мелкую оболочку STL. " +
                        "Увеличьте детализацию или укрупните этот элемент.");
            xs = refinedX; ys = refinedY; zs = refinedZ;
            return true;
        }

        static readonly double[] ShellOffsets = { -.125, .25, .5, .75, 1.125 };

        static readonly double[] InnerShellOffsets = { .25, .5, .75 };

        static void AddShellPlanes(SortedSet<double> grid, double lo, double hi, double[] offsets)
        {
            double extent = hi-lo;
            foreach (double fraction in offsets)
            {
                double value = lo + fraction*extent;
                if (value <= grid.Min || value >= grid.Max) continue;
                // Do not create a narrow slab between planes indistinguishable in the exported STL.
                double tolerance = Math.Max(1e-12, 4 * 1.1920928955078125e-7 * Math.Abs(value));
                if (!grid.GetViewBetween(value-tolerance, value+tolerance).Any()) grid.Add(value);
            }
        }
    }
}
