using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;

namespace Igtap.Tas.Core.Search
{
    public sealed class SearchRoutePreview
    {
        public int Checkpoints, Frames;
        public double Distance;
        public bool Winner;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool SelectedSeed;
        public string BlockedBy;
        public MotionVector[] Path = Array.Empty<MotionVector>();
        public RouteMarker[] Markers = Array.Empty<RouteMarker>();
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public FrameInput[] Inputs;
    }

    internal sealed class SearchRoutes
    {
        internal const int PreviewLimit = 12;

        internal sealed class Route
        {
            public int Checkpoints, Frames;
            public double Distance, Rank;
            public FrameInput[] Inputs;
            public string BlockedBy;
            public ArrivalKey Key;
        }

        internal readonly struct ArrivalKey : IEquatable<ArrivalKey>
        {
            private readonly int _x, _y, _vx, _vy, _movement, _phase;
            private readonly int _boxes;
            public ArrivalKey(MotionVector position, MotionVector velocity, int movement, double phase, int boxes = 0)
            {
                _boxes = boxes;
                _x = (int)Math.Floor(position.X / 12); _y = (int)Math.Floor(position.Y / 12);
                _vx = (int)Math.Floor(velocity.X / 90); _vy = (int)Math.Floor(velocity.Y / 90);
                _movement = movement; _phase = (int)(phase * 250);
            }
            public static ArrivalKey From(SearchState state)
            {
                var p = state.Player;
                int movement = (p.FacingRight ? 1 : 0) | (p.Grounded ? 2 : 0) | (p.OnWall ? 4 : 0) | (p.Dashing ? 8 : 0)
                    | (p.AirDashes << 4) | (p.AirJumps << 8) | ((state.WallJumps + 1) << 12);
                return new ArrivalKey(p.Position, p.Velocity, movement, state.Phase, state.BoxKey);
            }
            public bool Equals(ArrivalKey k) => _x == k._x && _y == k._y && _vx == k._vx && _vy == k._vy &&
                _movement == k._movement && _phase == k._phase && _boxes == k._boxes;
            public override bool Equals(object obj) => obj is ArrivalKey key && Equals(key);
            public override int GetHashCode() => HashCode.Combine(_x, _y, _vx, _vy, _movement, _phase) ^ _boxes;
        }

        private readonly int _count;
        private readonly List<Route> _routes = new List<Route>(PreviewLimit);
        public SearchRoutes(int count) { _count = count; }

        private int Compare(int progress, double distance, int frames, double rank, Route other)
        {
            int order = other.Checkpoints.CompareTo(progress);
            if (order != 0) return order;
            order = progress == _count ? rank.CompareTo(other.Rank) : distance.CompareTo(other.Distance);
            return order != 0 ? order : frames.CompareTo(other.Frames);
        }

        public void Offer(int progress, double distance, int frames, double rank, ArrivalKey key,
            Func<FrameInput[]> inputs, string blockedBy = null)
        {
            if (frames == 0 && blockedBy == null) return;
            lock (_routes)
            {
                if (_routes.Count == PreviewLimit && Compare(progress, distance, frames, rank, _routes[_routes.Count - 1]) >= 0) return;
                int existing = _routes.FindIndex(r => r.Checkpoints == progress && r.Key.Equals(key));
                if (existing >= 0)
                {
                    int order = Compare(progress, distance, frames, rank, _routes[existing]);
                    if (order >= 0)
                    {
                        if (order == 0 && _routes[existing].BlockedBy == null) _routes[existing].BlockedBy = blockedBy;
                        return;
                    }
                    _routes.RemoveAt(existing);
                }
                var route = new Route { Checkpoints = progress, Distance = distance, Frames = frames,
                    Rank = rank, Inputs = inputs(), BlockedBy = blockedBy, Key = key };
                int at = _routes.FindIndex(r => Compare(progress, distance, frames, rank, r) < 0);
                if (at < 0) _routes.Add(route); else _routes.Insert(at, route);
                if (_routes.Count > PreviewLimit) _routes.RemoveAt(PreviewLimit);
            }
        }

        public Route[] Snapshot() { lock (_routes) return _routes.ToArray(); }
        public bool MayKeep(int progress, double distance, int frames, double rank)
        {
            lock (_routes)
                return _routes.Count < PreviewLimit || Compare(progress, distance, frames, rank, _routes[_routes.Count - 1]) < 0;
        }

        public static SearchRoutePreview Preview(MotionVector[] path, int progress, double distance, int frames, bool winner, string blockedBy = null,
            FrameInput[] inputs = null)
        {
            // Only detached map thumbnails can be sampled. Playable partial
            // routes need one position per input for the timeline and diagnostics.
            const int MaxPoints = 480;
            if (inputs == null && path.Length > MaxPoints)
            {
                var sampled = new MotionVector[MaxPoints];
                for (int i = 0; i < MaxPoints; i++) sampled[i] = path[i * (path.Length - 1) / (MaxPoints - 1)];
                path = sampled;
            }
            return new SearchRoutePreview { Checkpoints = progress, Distance = distance, Frames = frames,
                Winner = winner, Path = path, BlockedBy = blockedBy, Inputs = inputs };
        }

        public static SearchRoutePreview[] Previews(SearchResult result, CheckpointRoute checkpoints,
            IEnumerable<SearchRoutePreview> attempts, SearchRoutePreview seed = null)
        {
            var alternatives = attempts.Where(a => a.Path.Length > 0)
                .OrderByDescending(a => a.Checkpoints).ThenBy(a => a.Distance).ThenBy(a => a.Frames);
            IEnumerable<SearchRoutePreview> sorted = alternatives;
            if (result.Inputs.Length > 0)
            {
                var winner = Preview(result.Path, checkpoints.Count, 0, result.Inputs.Length, true);
                sorted = new[] { winner }.Concat(alternatives.Where(a => a.Checkpoints != winner.Checkpoints ||
                    a.Frames != winner.Frames || !a.Path.SequenceEqual(winner.Path)));
            }
            if (seed == null) return sorted.Take(PreviewLimit).ToArray();
            return sorted.Where(a => a.Inputs == null || !a.Inputs.SequenceEqual(seed.Inputs))
                .Take(PreviewLimit - 1).Concat(new[] { seed }).ToArray();
        }
    }
}
