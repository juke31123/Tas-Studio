using System;

namespace Igtap.Tas.Core.Search
{
    // A coarse distance field only ranks branches. All movement and checkpoint
    // contacts still go through the selected simulator.
    internal sealed class GeometryGuide
    {
        private readonly double _left, _bottom, _cell;
        private readonly int _width, _height;
        private readonly bool[] _solid;
        private readonly Lazy<int[]>[] _fields;

        private GeometryGuide(SearchJob job, CheckpointRoute route)
        {
            double left = job.Start.Player.Position.X, right = left;
            double bottom = job.Start.Player.Position.Y, top = bottom;
            for (int i = 0; i < route.Count; i++)
            {
                var point = route[i];
                float rx = point.Gate?.HalfWidth ?? point.Radius, ry = point.Gate?.HalfHeight ?? point.Radius;
                left = Math.Min(left, point.X - rx); right = Math.Max(right, point.X + rx);
                bottom = Math.Min(bottom, point.Y - ry); top = Math.Max(top, point.Y + ry);
            }
            double margin = Math.Max(192, Math.Max(right - left, top - bottom) * .2);
            _left = left - margin; _bottom = bottom - margin;
            _cell = Math.Max(12, Math.Max(right - left + 2 * margin, top - bottom + 2 * margin) / 144);
            _width = (int)Math.Ceiling((right + margin - _left) / _cell);
            _height = (int)Math.Ceiling((top + margin - _bottom) / _cell);
            _solid = new bool[_width * _height];
            int budget = 1_000_000;
            foreach (var body in job.Geometry)
            {
                if (body.Kind != "solid" && body.Kind != "hazard") continue;
                if (body.MaxX < _left || body.MaxY < _bottom ||
                    body.MinX > _left + _width * _cell || body.MinY > _bottom + _height * _cell) continue;
                int x0 = X(Math.Max(body.MinX, _left)), x1 = X(Math.Min(body.MaxX, _left + (_width - .5) * _cell));
                int y0 = Y(Math.Max(body.MinY, _bottom)), y1 = Y(Math.Min(body.MaxY, _bottom + (_height - .5) * _cell));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                    {
                        if (_solid[y * _width + x]) continue;
                        if (--budget < 0) return;
                        _solid[y * _width + x] = Covers(body, _left + (x + .5) * _cell, _bottom + (y + .5) * _cell);
                    }
            }
            foreach (var zone in job.Options.ForbiddenZones)
            {
                if (zone.MaxX < _left || zone.MaxY < _bottom ||
                    zone.MinX > _left + _width * _cell || zone.MinY > _bottom + _height * _cell) continue;
                int x0 = Math.Max(0, X(Math.Max(zone.MinX, _left)));
                int x1 = Math.Min(_width - 1, X(Math.Min(zone.MaxX, _left + _width * _cell)));
                int y0 = Math.Max(0, Y(Math.Max(zone.MinY, _bottom)));
                int y1 = Math.Min(_height - 1, Y(Math.Min(zone.MaxY, _bottom + _height * _cell)));
                for (int y = y0; y <= y1; y++)
                    for (int x = x0; x <= x1; x++)
                        _solid[y * _width + x] = true;
            }
            _fields = new Lazy<int[]>[route.Count];
            for (int i = 0; i < _fields.Length; i++)
            {
                var target = route[i].Copy();
                _fields[i] = new Lazy<int[]>(() => Build(target));
            }
        }

        public static GeometryGuide Create(SearchJob job, CheckpointRoute route) =>
            job.Geometry.Length == 0 && job.Options.ForbiddenZones.Length == 0 ? null : new GeometryGuide(job, route);

        private int X(double x) => (int)Math.Floor((x - _left) / _cell);
        private int Y(double y) => (int)Math.Floor((y - _bottom) / _cell);
        private bool InBounds(int x, int y) => x >= 0 && x < _width && y >= 0 && y < _height;

        private bool Covers(SearchBody body, double x, double y)
        {
            if (body.Vertices.Length == 0) return true;
            bool inside = false;
            var previous = body.Vertices[body.Vertices.Length - 1];
            foreach (var point in body.Vertices)
            {
                double dx = point.X - previous.X, dy = point.Y - previous.Y;
                double length = dx * dx + dy * dy;
                if (length > 0)
                {
                    double t = Math.Max(0, Math.Min(1, ((x - previous.X) * dx + (y - previous.Y) * dy) / length));
                    double ex = x - previous.X - t * dx, ey = y - previous.Y - t * dy;
                    if (ex * ex + ey * ey <= _cell * _cell * .16) return true;
                }
                if ((point.Y > y) != (previous.Y > y) && x < point.X + (y - point.Y) * dx / dy) inside = !inside;
                previous = point;
            }
            return inside;
        }

        private int[] Build(SearchCheckpoint point)
        {
            var distance = new int[_solid.Length];
            Array.Fill(distance, -1);
            var queue = new int[distance.Length];
            int first = 0, end = 0;
            double rx = (point.Gate?.HalfWidth ?? point.Radius) + _cell * .71;
            double ry = (point.Gate?.HalfHeight ?? point.Radius) + _cell * .71;
            for (int y = Math.Max(0, Y(point.Y - ry)); y <= Math.Min(_height - 1, Y(point.Y + ry)); y++)
                for (int x = Math.Max(0, X(point.X - rx)); x <= Math.Min(_width - 1, X(point.X + rx)); x++)
                {
                    int at = y * _width + x;
                    double dx = _left + (x + .5) * _cell - point.X, dy = _bottom + (y + .5) * _cell - point.Y;
                    if (_solid[at] || (point.Gate == null ? dx*dx + dy*dy > rx*rx : Math.Abs(dx) > rx || Math.Abs(dy) > ry)) continue;
                    distance[at] = 0; queue[end++] = at;
                }
            for (; first < end; first++)
            {
                int at = queue[first], x = at % _width, y = at / _width;
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (!InBounds(x + dx, y + dy)) continue;
                        int next = at + dy * _width + dx;
                        if (distance[next] >= 0 || _solid[next] ||
                            (dx != 0 && dy != 0 && (_solid[at + dx] || _solid[at + dy * _width]))) continue;
                        distance[next] = distance[at] + 1; queue[end++] = next;
                    }
            }
            return distance;
        }

        public double ExtraDistance(MotionVector position, int checkpoint, double direct)
        {
            int x = X(position.X), y = Y(position.Y);
            if (_fields == null || checkpoint >= _fields.Length || !InBounds(x, y)) return 0;
            int distance = _fields[checkpoint].Value[y * _width + x];
            // Goal cells are generously seeded and diagonal moves cost one cell.
            // Only bias exploration when the field sees a meaningful detour.
            return distance < 0 ? 0 : Math.Max(0, distance * _cell - direct - _cell);
        }
    }
}
