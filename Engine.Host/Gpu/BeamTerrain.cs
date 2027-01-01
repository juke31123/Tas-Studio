using System;
using System.Collections.Generic;
using Igtap.Tas.Core.Search;

// Sparse 128-unit cells in world coordinates, shared by every checkpoint.
// A cell includes the player's footprint, turning offset, contact rays and
// a 64-unit sweep. Oversized colliders use the short global list instead.
internal static class BeamTerrain
{
    private const int MaxWords = 8 * 1024 * 1024, MaxCells = 262144;
    private static int Cell(float x)
    {
        if (!float.IsFinite(x) || Math.Abs(x) > 1e8f)
            throw new InvalidOperationException("GPU Search map coordinates are out of range.");
        return (int)Math.Floor(x / 128);
    }
    private static int F(float value) => BitConverter.SingleToInt32Bits(value);
    private static int Hash(int x, int y) => unchecked((x * 73856093) ^ (y * 19349663));

    internal static int[] Build(SearchJob job)
    {
        if (!float.IsFinite(job.OffsetX) || !float.IsFinite(job.OffsetY))
            throw new InvalidOperationException("Invalid GPU Search player offset.");
        var cells = new Dictionary<(int X, int Y), List<int>>();
        var large = new List<int>();
        var shapes = new List<int>();
        int references = 0;
        float px = Math.Max(32, job.HalfWidth + Math.Abs(job.OffsetX)) + 64;
        float py = Math.Max(40, job.HalfHeight + Math.Abs(job.OffsetY)) + 64;
        void Add(SearchBody body, int kind)
        {
            int id = shapes.Count;
            float radius = body.Radius;
            float left = body.MinX - radius, right = body.MaxX + radius;
            float bottom = body.MinY - radius, top = body.MaxY + radius;
            shapes.Add(F(left)); shapes.Add(F(bottom)); shapes.Add(F(right)); shapes.Add(F(top));
            shapes.Add(kind); shapes.Add(0);
            // Axis planes are implicit. Keep extra separating axes for rotated
            // boxes, slopes and convex pieces of composite colliders.
            var vertices = body.Vertices;
            double area = 0;
            for (int i = 0; i < vertices.Length; i++)
            {
                var a = vertices[i]; var b = vertices[(i + 1) % vertices.Length];
                area += (double)a.X * b.Y - (double)b.X * a.Y;
            }
            for (int i = 0; i < vertices.Length; i++)
            {
                var a = vertices[i]; var b = vertices[(i + 1) % vertices.Length];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                if (dx == 0 || dy == 0) continue;
                double inv = (area < 0 ? -1 : 1) / Math.Sqrt(dx * dx + dy * dy);
                float nx = (float)(dy * inv), ny = (float)(-dx * inv);
                shapes.Add(F(nx)); shapes.Add(F(ny)); shapes.Add(F(nx * a.X + ny * a.Y + radius));
                shapes[id + 5]++;
            }
            int x0 = Cell(left - px), x1 = Cell(right + px), y0 = Cell(bottom - py), y1 = Cell(top + py);
            long count = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
            if (count > 2048)
            {
                if (large.Count >= 64) throw new InvalidOperationException("Too many oversized GPU colliders.");
                large.Add(id); return;
            }
            references += (int)count;
            if (references > MaxWords || shapes.Count > MaxWords)
                throw new InvalidOperationException("GPU Search map exceeds its memory budget.");
            for (int x = x0; x <= x1; x++)
            for (int y = y0; y <= y1; y++)
            {
                if (!cells.TryGetValue((x, y), out var list)) cells.Add((x, y), list = new List<int>());
                if (cells.Count > MaxCells || list.Count >= 512)
                    throw new InvalidOperationException("GPU Search map is too dense.");
                list.Add(id);
            }
        }

        foreach (var body in job.Geometry)
        {
            if (body.PhysicsBox || body.Kind == "unsupported") continue;
            Add(body, body.Kind == "hazard" ? 1 : body.BlocksGroundRay ? 3 : body.IgnoreGroundRay ? 4 : 0);
        }
        foreach (var zone in job.Options.ForbiddenZones)
            Add(new SearchBody { MinX = zone.MinX, MinY = zone.MinY, MaxX = zone.MaxX, MaxY = zone.MaxY }, 2);

        int slots = 1;
        while (slots < cells.Count * 2) slots *= 2;
        int cursor = 4 + slots * 4, baseIndex = cursor + references + large.Count;
        if (baseIndex + shapes.Count > MaxWords) throw new InvalidOperationException("GPU Search terrain exceeds 32 MiB.");
        var words = new int[baseIndex + shapes.Count];
        words[0] = slots - 1; words[1] = cursor; words[2] = large.Count; words[3] = cells.Count;
        foreach (int id in large) words[cursor++] = baseIndex + id;
        foreach (var pair in cells)
        {
            int slot = Hash(pair.Key.X, pair.Key.Y) & (slots - 1);
            while (words[7 + slot * 4] != 0) slot = (slot + 1) & (slots - 1);
            int at = 4 + slot * 4;
            words[at] = pair.Key.X; words[at + 1] = pair.Key.Y;
            words[at + 2] = cursor; words[at + 3] = pair.Value.Count;
            foreach (int id in pair.Value) words[cursor++] = baseIndex + id;
        }
        shapes.CopyTo(words, baseIndex);
        return words;
    }
}
