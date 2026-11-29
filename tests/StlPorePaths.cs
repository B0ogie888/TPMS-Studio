using System;
using System.IO;
using TpmsStudio;

// Conservative through-channel test for the rectangular X-oriented reference coupon.
// Every cell touched by a triangle's enlarged bounding box is forbidden. Flood fill
// travels only through shared cell faces inside the coupon, with clearance on all
// four lateral sides. A positive path therefore fits a sphere of the given radius.
internal static class StlPorePaths
{
    internal static int Count(string path, Spec spec, double step, double radius)
    {
        double[] min = { spec.XMin, spec.YMin, spec.ZMin };
        double[] max = { spec.XMax, spec.YMax, spec.ZMax };
        int[] n = new int[3], low = new int[3], high = new int[3];
        double[] spacing = new double[3], faceMin = new double[3], faceMax = new double[3];
        for (int d = 0; d < 3; d++)
        {
            n[d] = (int)Math.Ceiling((max[d] - min[d]) / step);
            spacing[d] = (max[d] - min[d]) / n[d];
        }
        int row = n[0], plane = n[0]*n[1];
        var blocked = new bool[plane*n[2]];
        using (var input = new BinaryReader(File.OpenRead(path)))
        {
            input.BaseStream.Position = 80;
            uint faces = input.ReadUInt32();
            for (int face = 0; face < faces; face++)
            {
                input.BaseStream.Position += 12;
                for (int v = 0; v < 3; v++)
                    for (int d = 0; d < 3; d++)
                    {
                        double p = input.ReadSingle();
                        if (v == 0 || p < faceMin[d]) faceMin[d] = p;
                        if (v == 0 || p > faceMax[d]) faceMax[d] = p;
                    }
                input.ReadUInt16();
                for (int d = 0; d < 3; d++)
                {
                    low[d] = Math.Max(0,(int)Math.Floor((faceMin[d]-radius-min[d])/spacing[d] - 1e-8));
                    high[d] = Math.Min(n[d]-1,(int)Math.Floor((faceMax[d]+radius-min[d])/spacing[d] + 1e-8));
                }
                for (int z = low[2]; z <= high[2]; z++)
                    for (int y = low[1]; y <= high[1]; y++)
                    {
                        int offset = z*plane+y*row;
                        for (int x = low[0]; x <= high[0]; x++) blocked[offset+x] = true;
                    }
            }
        }
        for (int z = 0; z < n[2]; z++)
            for (int y = 0; y < n[1]; y++)
                if (Math.Min(y,n[1]-1-y)*spacing[1] < radius || Math.Min(z,n[2]-1-z)*spacing[2] < radius)
                    for (int x = 0; x < row; x++) blocked[z*plane+y*row+x] = true;

        var queue = new int[blocked.Length];
        int through = 0;
        for (int seed = 0; seed < blocked.Length; seed += row)
        {
            if (blocked[seed]) continue;
            bool reachesEnd = false;
            int head = 0, tail = 0;
            Enqueue(seed,blocked,queue,ref tail);
            while (head < tail)
            {
                int i = queue[head++];
                int x = i%row, y = (i/row)%n[1], z = i/plane;
                if (x == row-1) reachesEnd = true;
                if (x > 0) Enqueue(i-1,blocked,queue,ref tail);
                if (x+1 < row) Enqueue(i+1,blocked,queue,ref tail);
                if (y > 0) Enqueue(i-row,blocked,queue,ref tail);
                if (y+1 < n[1]) Enqueue(i+row,blocked,queue,ref tail);
                if (z > 0) Enqueue(i-plane,blocked,queue,ref tail);
                if (z+1 < n[2]) Enqueue(i+plane,blocked,queue,ref tail);
            }
            if (reachesEnd) through++;
        }
        return through;
    }

    private static void Enqueue(int cell, bool[] seen, int[] queue, ref int tail)
    {
        if (seen[cell]) return;
        seen[cell] = true;
        queue[tail++] = cell;
    }
}
