using System;
using System.Collections.Generic;

namespace Igtap.Tas.Core.Search
{
    // Positions are indexed by cursor. Cursor N is the result of input N-1.
    public struct RouteMarker
    {
        public int Cursor;
        public bool Wallclip;
    }

    // Small, transient sample. Capturing the world position while the frame
    // runs keeps the path continuous across floating-origin rebases.
    public struct RouteSample
    {
        public MotionVector Position;
        public float X, Y, BodyX;
        public bool Grounded, Right, Recent, Dash, Dead;
        public int Air, Wall;

        public static RouteSample From(StateProbe p)
        {
            string Field(string key) => p.MovementFields != null && p.MovementFields.TryGetValue(key, out var value) ? value : "";
            int.TryParse(Field("wallJumpsLeft"), out var wall);
            return new RouteSample { Position = p.MapPosition ?? new MotionVector(p.X, p.Y), X = p.VelocityX,
                Y = p.VelocityY, BodyX = p.BodyVelocityX, Grounded = p.Grounded, Right = p.FacingRight,
                Recent = Field("recentlyJumped") == "True", Dead = Field("isDead") == "True",
                Air = p.AirJumps, Wall = wall, Dash = p.Dashing };
        }

        public static RouteSample From(SearchState state)
        {
            var p = state.Player;
            return new RouteSample { Position = p.Position, X = p.ControlVelocity.X, Y = p.ControlVelocity.Y,
                BodyX = p.Velocity.X, Grounded = p.Grounded, Right = p.FacingRight, Recent = p.RecentlyJumped,
                Air = p.AirJumps, Wall = state.WallJumps, Dash = p.Dashing, Dead = p.Dead };
        }
    }

    // A turn is only marked if a jump actually follows it. This is a visual
    // inference from movement and ability usage, never a gameplay decision.
    internal sealed class RouteMarkers
    {
        private readonly List<RouteMarker> _events = new List<RouteMarker>();
        private RouteSample _previous;
        private int _turn, _updates;
        public RouteMarkers(RouteSample start) { _previous = start; }
        public void Observe(int cursor, RouteSample now, int updates)
        {
            var before = _previous;
            _previous = now;
            _updates += updates;
            if (before.Dead || now.Dead || before.Dash || now.Dash)
            { _turn = 0; return; }
            int side = now.Right ? 1 : -1;
            if (!before.Grounded && now.Right != before.Right && now.X * side > 1 && now.BodyX * side <= 1)
            { _turn = cursor; _updates = 0; }
            bool spent = now.Air < before.Air || now.Wall < before.Wall;
            if (now.Y > 0 && ((!before.Recent && now.Recent) || (now.Recent && now.Y > before.Y + 100) || spent && now.Y > before.Y))
            {
                if (_turn > 0 && _updates <= 2 && !spent)
                    _events.Add(new RouteMarker { Cursor = _turn, Wallclip = true });
                _events.Add(new RouteMarker { Cursor = cursor });
                _turn = 0;
            }
            if (now.Grounded && before.Grounded || _updates > 2) _turn = 0;
        }
        public RouteMarker[] Finish() => _events.ToArray();
    }

    public sealed class RouteTimeline
    {
        public static readonly RouteTimeline Empty = new RouteTimeline();
        public MotionVector[] Path = Array.Empty<MotionVector>();
        public RouteMarker[] Markers = Array.Empty<RouteMarker>();

        public static RouteTimeline Recorded(Movie movie, int end)
        {
            if (movie == null || !movie.MapStart.HasValue || end < 0 || end > movie.Frames.Count) return Empty;
            var start = movie.MapStart.Value;
            var marker = new RouteMarkers(start);
            var path = new MotionVector[end + 1];
            path[0] = start.Position;
            for (int i = 0; i < end; i++)
            {
                var frame = movie.Frames[i];
                if (!frame.MapSample.HasValue) return Empty;
                var sample = frame.MapSample.Value;
                path[i + 1] = sample.Position;
                marker.Observe(i + 1, sample, Math.Max(0, frame.FixedTicks));
            }
            return new RouteTimeline { Path = path, Markers = marker.Finish() };
        }
    }
}
