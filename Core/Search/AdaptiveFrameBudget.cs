using System;
using System.Threading;

namespace Igtap.Tas.Core.Search
{
    // One instance per section or checkpoint arrival. Shared by Wave workers.
    // All lengths are movie frames, including pauses and frames with no PU.
    internal sealed class AdaptiveFrameBudget
    {
        private readonly int _ceiling, _step;
        private readonly bool _keepAlternatives;
        private readonly object _gate = new object();
        private int _limit, _expansions, _progress, _stale, _deepest;
        private double _nearest = double.MaxValue;
        private bool _finished;
        internal int Estimate { get; }
        internal int Limit => Volatile.Read(ref _limit);
        internal bool Stalled => Volatile.Read(ref _stale) >= 512;

        internal static AdaptiveFrameBudget Create(SearchJob job, CheckpointRoute route, GeometryGuide guide) =>
            job.Options.UseAutomaticFrames ? new AdaptiveFrameBudget(job, route, guide) : null;

        private AdaptiveFrameBudget(SearchJob job, CheckpointRoute route, GeometryGuide guide)
        {
            _ceiling = job.Options.FrameLimit;
            _step = Math.Max(1, (job.Fps + 3) / 4);
            _keepAlternatives = job.Objective?.Next != null && (job.CollectArrivals || job.Objective.HasLookahead);
            _progress = route.AdvanceState(0, job.Start);
            Estimate = EstimateFrames(job, route, guide, _progress, _ceiling);
            int initial = Estimate + Math.Max(_step, Estimate / 4);
            // Improve Run must be able to replay even a long or partial selection in full.
            if (job.ImproveRoute) initial = Math.Max(initial, job.SeedInputs.Length);
            _limit = Math.Min(initial, _ceiling);
        }

        private static int EstimateFrames(SearchJob job, CheckpointRoute route, GeometryGuide guide, int first, int ceiling)
        {
            var player = job.Start.Player;
            var tuning = job.Parameters;
            var allowed = job.Options.Abilities;
            var unlocked = job.StartingUnlocks?.Abilities ?? SearchAbilities.None;
            bool dash = (allowed & SearchAbilities.Dash) != 0 &&
                (job.StartingUnlocks.HasValue && job.Objective == null
                    ? (unlocked & SearchAbilities.Dash) != 0
                    : player.AirDashes > 0 || tuning.DashUnlocked || (unlocked & SearchAbilities.Dash) != 0);
            bool climb = (allowed & SearchAbilities.Jump) != 0 && (job.Options.TryWallclips ||
                ((allowed & SearchAbilities.WallJump) != 0 && (job.WallJumpUnlocked || (unlocked & SearchAbilities.WallJump) != 0)) ||
                ((allowed & SearchAbilities.AirJump) != 0 && (player.AirJumps > 0 || tuning.DoubleJumpUnlocked)));
            double run = tuning.RunSpeed > 0 ? tuning.RunSpeed * 10d : 460;
            double burst = tuning.DashSpeed > 0 ? tuning.DashSpeed * 10d : 1670;
            double seconds = Math.Max(0, job.Start.FreezeRemaining);
            var position = player.Position;
            for (int i = first; i < route.Count; i++)
            {
                var target = route[i];
                double direct = route.DistanceToNext(i, position);
                double detour = guide?.ExtraDistance(position, i, direct) ?? 0;
                double dx = target.X - (double)position.X, dy = target.Y - (double)position.Y;
                double length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
                // A dash is a short burst. Applying its peak speed to the whole
                // route would systematically underestimate long sections.
                double distance = direct + detour;
                if (dash && (i != first || player.AirDashes > 0 || player.Grounded))
                    distance -= Math.Min(distance * .45, Math.Max(0, burst - run) * .10);
                if (i == first)
                {
                    double Project(MotionVector v) => (v.X * dx + v.Y * dy) / length;
                    double carry = Math.Max(Project(player.Velocity), Project(player.Momentum));
                    distance -= Math.Min(distance * .4, Math.Max(0, carry - run) * .15);
                }
                double ascent = direct * Math.Max(0, dy) / length;
                seconds += .10 + (distance + ascent * (climb ? .35 : .8)) / run;
                position = new MotionVector(target.X, target.Y);
            }
            if (double.IsNaN(seconds) || double.IsInfinity(seconds)) return ceiling;
            return (int)Math.Min(ceiling, Math.Ceiling(Math.Max(.35, seconds) * job.Fps));
        }

        // Observe simulated, live endpoints only. Distance gates early growth,
        // never the right to explore a detour that reaches the current limit.
        internal void Observe(int depth, int progress, double distance)
        {
            if (Volatile.Read(ref _finished)) return;
            lock (_gate)
            {
                _deepest = Math.Max(_deepest, depth);
                if (_finished) return;
                if (progress > _progress || progress == _progress && distance < _nearest - .01)
                {
                    _progress = progress;
                    _nearest = distance;
                    _stale = 0;
                }
                else if (_stale < 512) _stale++;
                if (_limit >= _ceiling) return;
                bool promising = progress == _progress && distance <= _nearest * 1.15 + 1;
                if (depth >= _limit || promising && depth >= _limit - _limit / 6)
                {
                    Volatile.Write(ref _limit, Math.Min(_ceiling, _limit + Math.Max(_step, _limit / 2)));
                    _expansions++;
                }
            }
        }

        internal void Found(int frames)
        {
            lock (_gate)
            {
                Volatile.Write(ref _finished, true);
                _stale = 0;
                // Intermediate arrivals with useful momentum may take longer.
                if (!_keepAlternatives) Volatile.Write(ref _limit, Math.Min(_limit, frames));
            }
        }

        internal void Report(SearchResult result)
        {
            lock (_gate)
            {
                result.EstimatedFrames = Estimate;
                result.ActiveFrameLimit = _limit;
                result.FrameExpansions = _expansions;
                result.Depth = Math.Max(result.Depth, _deepest);
            }
        }
    }
}
