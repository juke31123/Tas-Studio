using System;

namespace Igtap.Tas.Core.Search
{
    // Effective speeds are zero when the map author disabled that interaction.
    // These are estimates for choosing inputs. Only the simulator moves a box.
    internal readonly struct BoxOpportunity
    {
        internal readonly int Face;
        internal readonly float Toward, Gap, Height, PushSpeed, LaunchSpeed;
        internal BoxOpportunity(int face, float toward, float gap, float height, float pushSpeed, float launchSpeed)
        {
            Face = face; Toward = toward; Gap = gap; Height = height;
            PushSpeed = pushSpeed; LaunchSpeed = launchSpeed;
        }

        internal int WalkPatterns => PushSpeed > 0 ? 5 : 0;
        internal int Patterns(SearchState state, SearchAbilities allowed)
        {
            var p = state.Player;
            bool launch = LaunchSpeed > 0 && (allowed & SearchAbilities.Dash) != 0 &&
                p.AirDashes > 0 && p.DashCooldown <= 0 && !p.Dashing && !state.Previous.Down(Buttons.Dash);
            return 3 + WalkPatterns + (launch ? 2 : 0);
        }
    }

    // A proposal generates controller rows only. Each is subject to the same
    // physics, ability restrictions, hazards and checkpoint tests as any step.
    internal sealed class BoxApproach
    {
        private readonly IBoxSearchSimulation _world;
        private readonly int _face, _takeoff, _hold;
        private readonly float _toward;
        private readonly long _start;
        private long _jumpAt = -1;
        private bool _airborne, _landed, _launch;

        internal BoxApproach(IBoxSearchSimulation world, BoxOpportunity box, long start, int pattern)
        {
            _world = world;
            _face = box.Face;
            _toward = box.Toward;
            _start = start;
            _hold = Math.Min(18, 5 + (pattern % 3) * 5 + (int)Math.Max(0, (box.Height - 64) / 24));
            if (pattern < 3) return;
            // Estimate approach + displacement in 50 Hz physics updates.
            // Leave time in the two-second rollout to land and jump again.
            _launch = pattern >= 3 + box.WalkPatterns;
            float speed = _launch ? box.LaunchSpeed : box.PushSpeed;
            float distance = _launch ? (pattern == 3 + box.WalkPatterns ? 64 : 160) : pattern < 6 ? 24 : 96;
            double approach = _launch ? box.Gap / 33f : 2 + box.Gap / 9.2f;
            _takeoff = Math.Min(60, (int)Math.Ceiling(approach) + (int)Math.Ceiling(distance * 50 / speed));
        }

        internal FrameInput Input(SearchState state, float goalX)
        {
            long elapsed = state.Pus - _start;
            if (_launch)
            {
                _launch = false;
                return new FrameInput { X = _toward, Held = Buttons.Dash };
            }
            if (elapsed < _takeoff || state.Player.Dashing) return new FrameInput { X = _toward };
            if (_jumpAt < 0) _jumpAt = elapsed;
            var p = state.Player;
            _airborne |= !p.Grounded;
            _landed |= _airborne && p.Grounded;
            float target = _landed ? goalX : _world.BoxLandingX(_face);
            float error = target - p.Position.X - p.Velocity.X * .045f;
            return new FrameInput
            {
                X = Math.Abs(error) <= 4 ? 0 : Math.Sign(error),
                Held = _landed || elapsed < _jumpAt + _hold ? Buttons.Jump : Buttons.None
            };
        }
    }
}
