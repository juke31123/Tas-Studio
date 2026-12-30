using System;
using System.Collections.Generic;
using System.Linq;

namespace Igtap.Tas.Core.Search
{
    // Positions are indexed by cursor. Cursor n is the position AFTER input n - 1.
    // Analyze just the selected section and final contenders, never worker steps.
    internal sealed class RouteCrossings
    {
        private readonly List<(int First, int Last)> _loops = new List<(int, int)>();
        internal int Count => _loops.Count;
        internal bool Limited { get; private set; }

        internal static RouteCrossings Find(MotionVector[] path)
        {
            var scan = new RouteCrossings();
            if (path.Length < 4) return scan;
            // Repeated samples between PUs are one vertex, but keep the actual
            // frame indices so the splice doesn't compress the rest of the TAS.
            var vertices = new List<int> { 0 };
            for (int i = 1; i < path.Length; i++)
                if (path[i].X != path[i-1].X || path[i].Y != path[i-1].Y) vertices.Add(i);
            if (vertices.Count < 4) return scan;
            MotionVector Point(int i) => path[vertices[i]];
            bool useX = path.Max(p => p.X) - path.Min(p => p.X) >= path.Max(p => p.Y) - path.Min(p => p.Y);
            float Axis(MotionVector p) => useX ? p.X : p.Y;
            float Low(int i) => Math.Min(Axis(Point(i-1)), Axis(Point(i)));
            // Sweep the longer axis. Bound work even for a pathological route
            // oscillating thousands of times through the same tiny area.
            var order = Enumerable.Range(1, vertices.Count - 1).OrderBy(Low).ToArray();
            int comparisons = 0;
            for (int a = 0; a < order.Length; a++)
            {
                int i = order[a];
                float high = Math.Max(Axis(Point(i-1)), Axis(Point(i)));
                for (int b = a + 1; b < order.Length && Low(order[b]) <= high; b++)
                {
                    if (++comparisons > 1000000 || scan.Count >= 4096)
                    { scan.Limited = true; return scan; }
                    int j = order[b];
                    if (Math.Abs(i-j) < 2) continue;
                    if (Crosses(Point(i-1), Point(i), i+1 < vertices.Count ? Point(i+1) : (MotionVector?)null,
                                Point(j-1), Point(j), j+1 < vertices.Count ? Point(j+1) : (MotionVector?)null))
                        scan._loops.Add((vertices[Math.Min(i,j)], vertices[Math.Max(i,j)]));
                }
            }
            return scan;
        }

        private static double Side(MotionVector a, MotionVector b, MotionVector p) =>
            ((double)b.X-a.X) * ((double)p.Y-a.Y) - ((double)b.Y-a.Y) * ((double)p.X-a.X);

        private static bool Crosses(MotionVector a, MotionVector b, MotionVector? afterB,
            MotionVector c, MotionVector d, MotionVector? afterD)
        {
            // Count each pass once, on the incoming segment. Ignore retracing,
            // touching a corner then turning back, and ending on an old line.
            double sa = Side(c,d,a), sb = Side(c,d,b), sc = Side(a,b,c), sd = Side(a,b,d);
            if (sa == 0 || sc == 0 || sa * sb > 0 || sc * sd > 0) return false;
            if (sb != 0 && sd != 0) return true;
            if (sb == 0 && !afterB.HasValue || sd == 0 && !afterD.HasValue) return false;
            if (sb != 0) return sc * Side(a,b,afterD.Value) < 0;
            if (sd != 0) return sa * Side(c,d,afterB.Value) < 0;

            // Both visits landed on the same vertex. The two pairs of rays
            // must alternate around it, even when either pass bends there.
            double Angle(MotionVector p) => Math.Atan2((double)p.Y-b.Y, (double)p.X-b.X);
            double first = Angle(a), second = Angle(afterB.Value);
            double left = Angle(c), right = Angle(afterD.Value);
            if (left == first || left == second || right == first || right == second) return false;
            bool Between(double angle) => angle > Math.Min(first,second) && angle < Math.Max(first,second);
            return Between(left) != Between(right);
        }

        // Bias a fraction of ordinary Beam mutations toward either visit.
        // The caller caches this scan on the particular route being refined.
        internal int NearbyFrame(Random random, int fps, int length)
        {
            var loop = _loops[random.Next(Count)];
            int cursor = random.Next(2) == 0 ? loop.First : loop.Last;
            int pu = (fps + 49) / 50;
            return Math.Max(0, Math.Min(length-1, cursor + random.Next(-4 * pu, pu + 1)));
        }

        internal List<FrameInput[]> Shortcuts(FrameInput[] inputs, FrameInput previous, int fps,
            MotionVector[] path, CheckpointRoute route)
        {
            var seeds = new List<FrameInput[]>();
            if (Count == 0 || inputs.Length < 2) return seeds;
            var progress = route.Progress(path);
            var loops = _loops.OrderBy(c => progress[c.Last] - progress[c.First])
                .ThenByDescending(c => c.Last-c.First).ThenBy(c => c.First).Take(12).ToArray();
            // Try each loop before varying which side of a PU the cut lands on.
            // Bound additional seed memory and leave room for ordinary refinement.
            int pu = (fps + 49) / 50;
            int budget = Math.Min(12, 60000 / inputs.Length);
            var seen = new HashSet<(int, int)>();
            foreach (var shift in new[] { (0,0), (-1,-1), (0,-1), (-1,0), (pu,0), (0,-pu), (pu,pu), (-pu,-pu) })
            foreach (var loop in loops)
            {
                int first = loop.First + shift.Item1, last = loop.Last + shift.Item2;
                if (first < 0 || first >= last || last > inputs.Length || !seen.Add((first,last))) continue;
                FrameInput[] rows;
                if (progress[first] == progress[last])
                {
                    if (last == inputs.Length) continue;
                    rows = new FrameInput[inputs.Length - (last-first)];
                    Array.Copy(inputs, rows, first);
                    Array.Copy(inputs, last, rows, first, inputs.Length-last);
                    rows[first] = SectionSearch.RebaseInput(rows[first], inputs[last-1], first == 0 ? previous : rows[first-1]);
                }
                else
                {
                    // This loop contains a checkpoint. Preserve takeoffs and
                    // try steering toward the next goal or coasting into the turn.
                    int at = shift.Item2 < 0 ? last - 1 : first;
                    int from = Math.Max(0, at - 2*pu);
                    float x = shift.Item1 < 0 ? 0 : Math.Sign(route.Next(progress[from]).X - path[from].X);
                    rows = (FrameInput[])inputs.Clone();
                    for (int i = from; i < Math.Min(inputs.Length, at + pu); i++) rows[i].X = x;
                    if (SectionSearch.SameRows(inputs, rows)) continue;
                }
                if (seeds.Any(seed => SectionSearch.SameRows(seed, rows))) continue;
                seeds.Add(rows);
                if (seeds.Count >= budget) return seeds;
            }
            return seeds;
        }
    }
}
