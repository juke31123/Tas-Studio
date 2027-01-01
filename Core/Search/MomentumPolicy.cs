using System;

namespace Igtap.Tas.Core.Search
{
    // Speed references for a flat stretch. Never clamp physics or reject a
    // faster route (springs, movers and custom maps can change the result).
    internal static class MomentumPolicy
    {
        internal const float HorizontalLimit = 5000f;
        internal static float HorizontalTarget(SearchOptions options, MovementParameters tuning, bool dash, bool omni)
        {
            float run = tuning.RunSpeed > 0 ? tuning.RunSpeed * 10 : 460;
            if (!dash || (options.Abilities & SearchAbilities.Dash) == 0) return run;
            float burst = tuning.DashSpeed > 0 ? tuning.DashSpeed * 10 : 1670;
            if ((options.Abilities & SearchAbilities.Jump) == 0) return Math.Max(run, burst);
            if (omni && (options.DisabledUpgrades & SearchUpgrades.OmniDash) == 0) return HorizontalLimit;
            // A forward super adds 90 * 10 momentum before the first PU's drag.
            float drag = tuning.MomentumDecay > 0 ? tuning.MomentumDecay : 1.11f;
            float flat = tuning.FlatMomentumDecay > 0 ? tuning.FlatMomentumDecay : 4;
            return Math.Max(run, burst + Math.Max(0, 900 * (1 - drag * FrameTiming.NativePuSeconds) - flat));
        }

        internal static double Credit(MotionVector position, MotionVector velocity, MotionVector momentum,
            SearchCheckpoint target, float horizontalTarget = 0)
        {
            if (target == null) return 0;
            double dx = target.X - position.X, dy = target.Y - position.Y;
            double forward = dx * velocity.X + dy * velocity.Y;
            if (forward <= 0) return 0;
            double carry = Math.Max(0, dx * momentum.X + dy * momentum.Y);
            // Up to one more PU of credit near the attainable horizontal
            // speed. Only reward forward travel, never stored speed into a wall.
            double bonus = 0;
            if (horizontalTarget > 0 && dx * velocity.X > 0)
            {
                double fraction = Math.Min(1, Math.Abs(velocity.X) / horizontalTarget);
                bonus = Math.Min(forward, dx * velocity.X) * fraction * FrameTiming.NativePuSeconds;
            }
            if (carry == 0 && bonus == 0) return 0;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            double remaining = target.Gate == null ? Math.Max(0, distance - target.Radius) :
                CheckpointRoute.Distance(position.X, position.Y, target) - target.Radius;
            // Fade near the checkpoint. A high-speed pass outside the radius
            // must still cost more than actually reaching the point.
            return Math.Min(remaining * .25, (Math.Min(carry, forward) * .06 + bonus) / distance);
        }

        internal static bool CanTryLaunch(SearchOptions options) => options.MaintainMomentum &&
            (options.Abilities & (SearchAbilities.Jump | SearchAbilities.Dash)) == (SearchAbilities.Jump | SearchAbilities.Dash);

        internal static bool CanTryBounces(SearchOptions options) =>
            CanTryLaunch(options) && (options.DisabledUpgrades & SearchUpgrades.OmniDash) == 0;

        internal static FrameInput[] Super(int fps, int remaining, int side)
        {
            int dashFrames = Math.Max(1, (int)Math.Ceiling(fps * .035));
            int length = Math.Min(remaining, (int)Math.Ceiling(fps * .14));
            if (length <= dashFrames) return Array.Empty<FrameInput>();
            var rows = new FrameInput[length];
            for (int i = 0; i < length; i++)
                rows[i] = new FrameInput { X = side, Held = i < dashFrames ? Buttons.Dash : Buttons.Jump };
            return rows;
        }

        internal static FrameInput[][] Trials(int fps, int remaining, float vx, float momentumX, float height, float dashSpeed)
        {
            if (dashSpeed <= 0 || remaining < 2) return Array.Empty<FrameInput[]>();
            int side = Math.Sign(vx);
            bool bounce = side * momentumX >= 250;
            // Dash straight down to preserve an existing boost, or down and
            // forward to set up a hyper/ultra. Buffer Jump around touchdown.
            FrameInput[] Build(bool vertical)
            {
                double fall = Math.Max(0, height - 34) / dashSpeed * (vertical ? 1 : Math.Sqrt(2));
                // Keep Down held until the dash actually starts. An almost
                // expired cooldown can defer the buffered input by one PU.
                double press = Math.Max(.04, .05 + fall + (vertical ? -.04 : .02));
                int jump = Math.Max(1, (int)Math.Round(fps * press));
                int length = Math.Min(remaining, (int)Math.Ceiling(fps * (fall + (vertical ? .17 : .19))));
                if (jump >= length) return Array.Empty<FrameInput>();
                var rows = new FrameInput[length];
                for (int i = 0; i < length; i++)
                    rows[i] = i < jump ? new FrameInput { X = vertical ? 0 : side, Y = -1, Held = Buttons.Dash } :
                        new FrameInput { X = side, Held = Buttons.Jump };
                return rows;
            }
            var diagonal = Build(false);
            if (!bounce) return diagonal.Length == 0 ? Array.Empty<FrameInput[]>() : new[] { diagonal };
            var down = Build(true);
            if (down.Length == 0) return Array.Empty<FrameInput[]>();
            return diagonal.Length == 0 ? new[] { down } : new[] { down, diagonal };
        }
    }

    internal interface IMomentumSearchSimulation
    {
        FrameInput[][] MomentumInputs(int framesRemaining, SearchCheckpoint target, bool start, Func<bool> stop);
    }
}
