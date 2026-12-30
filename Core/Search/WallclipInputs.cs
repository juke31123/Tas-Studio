using System;
using System.Collections.Generic;

namespace Igtap.Tas.Core.Search
{
    internal static class WallclipInputs
    {
        internal static float ClearanceCost(int wallSide, float wallX, float colliderEdge, float velocityX)
        {
            if (!Movie.Finite(wallX) || !Movie.Finite(colliderEdge) || !Movie.Finite(velocityX))
                return float.PositiveInfinity;
            float clearance = wallSide * (wallX - colliderEdge);
            float separation = clearance >= 0 ? clearance : -3 * clearance;
            float outwardDrift = Math.Max(0, -wallSide * velocityX) * (float)FrameTiming.PuSeconds;
            return separation + 2 * outwardDrift;
        }

        public static IEnumerable<FrameInput[]> CrossUnder(int travelSide, bool launch, bool heldJump, int fps, double phase,
            float scale, int travelPus, int turnPus, int limit)
        {
            double framesPerPu = FrameTiming.PuSeconds * fps / scale;
            if (limit < 3 || !(framesPerPu > 0 && framesPerPu <= 16)) yield break;
            int next = FrameTiming.FramesUntilPu(phase, fps, scale);
            int span = (int)Math.Ceiling(framesPerPu);
            int AtPu(int count) => next + (int)Math.Ceiling((count - 1) * framesPerPu);
            int takeoff = launch && heldJump ? 1 : 0;

            // Cross below the wall, let horizontal motion settle, then turn
            // toward its far face while still rising. Try the alignment on
            // either side of the estimate as well as a few later jump timings.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int travel = AtPu(Math.Max(1, travelPus + (attempt == 1 ? -1 : attempt == 2 ? 1 : 0)));
                int turn = Math.Max(travel + span, takeoff + AtPu(turnPus + Math.Max(0, attempt - 2)));
                if (turn + 1 >= limit) continue;

                var rows = TurnAndJump(-travelSide, 0, turn, 1, 4 * span + 1, limit);
                for (int i = 0; i < turn; i++)
                {
                    rows[i].X = i < travel ? travelSide : 0;
                    rows[i].Held = (launch ? i >= takeoff : heldJump) ? Buttons.Jump : Buttons.None;
                }
                yield return rows;
            }
        }

        public static IEnumerable<FrameInput[]> Setups(int side, bool launch, bool heldJump, int fps, double phase,
            float scale, int travelPus, int risePus, int lateTurnPus, int limit)
        {
            double framesPerPu = FrameTiming.PuSeconds * fps / scale;
            if (limit < 3 || !(framesPerPu > 0 && framesPerPu <= 16)) yield break;
            int next = FrameTiming.FramesUntilPu(phase, fps, scale);
            int span = (int)Math.Ceiling(framesPerPu);
            int AtPu(int count) => count == 0 ? 0 : next + (int)Math.Ceiling((count - 1) * framesPerPu);
            int approach = AtPu(travelPus);
            int rise = AtPu(risePus);
            int lateTurn = AtPu(lateTurnPus);

            // Try a tap and longer reversals. The delayed takeoff lets the
            // player line up horizontally before jumping to an overhead wall.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                int takeoff = launch && attempt == 2 ? approach : 0;
                if (launch && heldJump && takeoff == 0) takeoff = 1;

                int away = Math.Max(approach, takeoff + rise);
                if (launch) away = Math.Max(away, takeoff + span);
                if (attempt == 1) away = Math.Max(away, takeoff + lateTurn);
                if (attempt == 2) away += span;
                int toward = away + (attempt == 0 ? 1 : attempt * span);
                int jump = toward + (attempt == 1 ? span : 1);
                if (jump >= limit) continue;

                var rows = new FrameInput[Math.Min(limit, jump + 4 * span + 1)];
                for (int i = 0; i < rows.Length; i++)
                {
                    float x = i < approach ? side : i < away ? 0 : i < toward ? -side : side;
                    bool held = i >= jump || (i < toward && (launch ? i >= takeoff : heldJump));
                    rows[i] = new FrameInput { X = x, Held = held ? Buttons.Jump : Buttons.None };
                }
                yield return rows;
            }
        }

        public static IEnumerable<FrameInput[]> Approach(int side, bool facingRight, float y, bool heldJump, int fps, double phase, float scale,
            int travelPus, int risePus, int limit)
        {
            double framesPerPu = FrameTiming.PuSeconds * fps / scale;
            if (limit < 3 || !(framesPerPu > 0 && framesPerPu <= 16)) yield break;
            int span = (int)Math.Ceiling(framesPerPu);
            int next = FrameTiming.FramesUntilPu(phase, fps, scale);
            int waitPus = Math.Max(travelPus, risePus);
            int turn = travelPus == 0 ? (facingRight ? -1 : 1) : -side;
            for (int wait = Math.Max(1, waitPus - 1); wait <= waitPus + 1; wait++)
            {
                int boundary = next + (int)Math.Ceiling((wait - 1) * framesPerPu);
                for (int lead = Math.Max(1, boundary - 1); lead <= boundary && lead + 1 < limit; lead++)
                {
                    var rows = TurnAndJump(turn, y, lead, 1, 4 * span + 1, limit);
                    for (int i = 0; i < lead; i++)
                    {
                        // Hold or re-press Jump to preserve the ascent before
                        // releasing it for the wall turn's fresh jump edge.
                        rows[i].Held = heldJump ? Buttons.Jump : Buttons.None;
                        rows[i].X = travelPus == 0 ? 0 : side;
                    }
                    yield return rows;
                }
            }
        }

        public static IEnumerable<FrameInput[]> ForWall(int side, bool facingRight, float y, int fps,
            double phase, float scale, int framesRemaining)
        {
            double framesPerPu = FrameTiming.PuSeconds * fps / scale;
            if (framesRemaining < 2 || !(framesPerPu > 0 && framesPerPu <= 16)) yield break;

            int untilPu = FrameTiming.FramesUntilPu(phase, fps, scale);
            int puSpan = (int)Math.Ceiling(framesPerPu);
            int jumpHold = 2 * puSpan + 1;
            int turn = facingRight ? -1 : 1;
            yield return TurnAndJump(turn, y, 0, 1, jumpHold, framesRemaining);
            if (untilPu > 1 && untilPu < framesRemaining)
                yield return TurnAndJump(turn, y, 0, untilPu, jumpHold, framesRemaining);
            if (untilPu + 1 < framesRemaining)
                yield return TurnAndJump(turn, y, 0, untilPu + 1, jumpHold, framesRemaining);

            // If already facing away, try one PU toward the wall before turning back.
            int lead = untilPu + 1;
            if (facingRight != (side > 0) && lead + 1 < framesRemaining)
                yield return TurnAndJump(-side, y, lead, 1, jumpHold, framesRemaining);
        }

        internal enum ClimbEntry { Aligned, TurningIn, JumpBuffered }

        // A near-stationary ascent with the player's back to the wall. The game
        // checks the current facing before applying the next horizontal input.
        // Reverse on the jump PU itself, then coast with the stick centered.
        public static IEnumerable<FrameInput[]> Climb(int side, float y, bool heldJump, int fps,
            double phase, float scale, float speed, float jumpForce, float gravity, int limit,
            ClimbEntry entry, float targetRise, bool approaching = false)
        {
            double span = FrameTiming.PuSeconds * fps / scale;
            // If several PUs share a frame there may be no intervening input
            // slot. Leave those schedules to the existing short-turn trials.
            if (limit < 3 || !(span >= 1 && span <= 16) || !(gravity > 0) || !(jumpForce > 0)) yield break;

            // Zero-based movie frame containing the kth PU. Inputs are read
            // after physics, so the last chance to steer a PU is one row earlier.
            int Pu(int k) => (int)Math.Ceiling((k * FrameTiming.PuSeconds - phase) * fps / scale - 1e-9) - 1;
            int first = Pu(1) == 0 ? 2 : 1;
            int tail = 2 * (int)Math.Ceiling(span) + 1;
            // Movement cuts a held normal jump below 580. Turning at the cut
            // gives a low vertical speed for the next PU's front ground ray.
            int Cut(float vy) => (int)Math.Floor((vy - 580f) / gravity) + 1;
            int Late(float vy) => Math.Max(1, (int)Math.Floor((vy - 200f) / gravity));

            FrameInput[] Build(int turnPu, int launchPu, int returnPu, int coastPus = 0)
            {
                int turn = turnPu > 0 ? Pu(turnPu) - 1 : -1;
                int release = turnPu > 1 ? Math.Max(0, Pu(turnPu - 1) - 1) : 0;
                int launch = launchPu > 0 ? Pu(launchPu) : -1;
                int back = Pu(returnPu) - 1;
                int press = Pu(returnPu + 1) - 1;
                if (back <= launch || press <= back || press + 1 >= limit) return null;
                int center = press + tail + 1;
                int end = coastPus == 0 ? center : Math.Max(center, Pu(returnPu + 1 + coastPus) + 1);
                var rows = new FrameInput[Math.Min(limit, end)];
                for (int i = 0; i < rows.Length; i++)
                {
                    // Enter for one PU. Press Jump after turning in, and steer
                    // away for exactly the PU that consumes that jump.
                    bool entering = i >= turn && i < launch - 1;
                    bool returning = i >= back && i < center;
                    float x = i == launch - 1 ? -side : (entering || returning ? side : 0);
                    bool jump = i >= press || i < back &&
                        (turnPu == 0 ? heldJump : i > turn || heldJump && i < release);
                    rows[i] = new FrameInput { X = x, Y = y, Held = jump ? Buttons.Jump : Buttons.None };
                }
                return rows;
            }

            // Cut one PU before turning in so the apex acceleration helps
            // reverse direction. A buffered first jump needs only the exit.
            bool pendingJump = entry == ClimbEntry.JumpBuffered;
            int ready = entry == ClimbEntry.TurningIn && !heldJump ? 1 : first;
            int turnIn = pendingJump ? 0 : Math.Max(ready, 1 + (int)Math.Ceiling((speed - 200f) / gravity));
            int takeoff = turnIn + 1;
            int earliest = Math.Max(1, Cut(jumpForce));
            int latest = Late(jumpForce);

            // For a high target, split the climb roughly evenly. Each jump's
            // early PUs contribute more height than its late PUs. Include the
            // game's 5-unit takeoff lift, then let real physics test the guess.
            float Rise(int n) => 5f + FrameTiming.NativePuSeconds * n * (jumpForce - gravity * (n - 1) * .5f);
            if (approaching)
            {
                // Account for upward travel before the turn. Otherwise the
                // second jump is scheduled as though the climb starts here.
                int coast = Math.Max(0, turnIn - 2);
                targetRise -= FrameTiming.NativePuSeconds * coast * (speed - gravity * (coast + 1) * .5f);
            }
            if (speed < 580 && targetRise > Rise(latest) && targetRise <= 2 * Rise(latest) + Rise(1))
            {
                int split = earliest;
                while (split < latest && 2 * Rise(split) < targetRise) split++;
                if (Build(turnIn, takeoff, takeoff + split, split + 2) is FrameInput[] balanced) yield return balanced;
            }
            if (approaching) yield break;

            // Also handle a search resumed partway up the wall, e.g. when a
            // checkpoint ends the first half of the linked sequence.
            if (!pendingJump && heldJump && speed > 200)
            {
                // Try an early cut, the observed three-PU delay for extra
                // height, and a late return just before the apex.
                int early = Math.Max(first, Cut(speed));
                int middle = Math.Max(first, Cut(speed) + 3);
                int late = Math.Max(first, Late(speed));
                if (Build(0, 0, middle) is FrameInput[] coast) yield return coast;
                if (early != middle && Build(0, 0, early) is FrameInput[] fast) yield return fast;
                if (late > middle && Build(0, 0, late) is FrameInput[] high) yield return high;
                if (speed >= 580f) yield break;
            }

            int preferred = earliest + 3;
            if (Build(turnIn, takeoff, takeoff + preferred) is FrameInput[] linked) yield return linked;
            if (Build(turnIn, takeoff, takeoff + earliest) is FrameInput[] shorter) yield return shorter;
            if (latest > preferred && Build(turnIn, takeoff, takeoff + latest) is FrameInput[] taller) yield return taller;
        }

        public static IEnumerable<FrameInput[]> Reclip(int side, float y, bool heldJump, int fps,
            double phase, float scale, int escapePus, int cutPus, int apexPus, int limit, bool facingAway = false)
        {
            double framesPerPu = FrameTiming.PuSeconds * fps / scale;
            if (limit < 3 || !(framesPerPu > 0 && framesPerPu <= 16)) yield break;

            // FixedUpdate sees the previous input update. If the next frame
            // already has a PU, allow for it before timing the reversal.
            int firstPu = FrameTiming.FramesUntilPu(phase, fps, scale) == 1 ? 1 : 0;
            int AtPu(int count) => Math.Max(1, (int)Math.Ceiling((count + firstPu) * framesPerPu - phase * fps / scale - 1e-9) - 1);
            int tap = AtPu(1), exit = AtPu(escapePus);
            int cut = AtPu(cutPus), apex = AtPu(apexPus), later = AtPu(apexPus + 1);
            int tail = 2 * (int)Math.Ceiling(framesPerPu) + 1;
            var timings = new (int Exit, int Turn, int Release, int JumpDelay)[]
            {
                (tap, tap, tap, 1),
                (exit, exit, exit, 1),
                // Turn out on an input frame, then preserve the ascent beside
                // the wall. Try pressing Jump on the return turn and just after it.
                (1, apex, apex - 1, 0),
                (0, apex, apex - 1, 0),
                (1, later, later - 1, 1),
                (exit, Math.Max(exit, AtPu(cutPus + 1)), cut, 1),
                (tap, Math.Max(tap, AtPu(cutPus + 1)), cut, 1),
                (exit, Math.Max(exit, apex), Math.Max(exit, apex) - 1, 1),
                (exit, Math.Max(exit, later), Math.Max(exit, apex), 1),
            };
            var seen = new HashSet<(int, int, int, int)>();
            foreach (var timing in timings)
            {
                if (timing.Exit == 0 && !facingAway) continue;
                int press = timing.Turn + timing.JumpDelay;
                int release = heldJump ? Math.Max(0, Math.Min(timing.Release, press - 1)) : 0;
                if (press >= limit || !seen.Add((timing.Exit, timing.Turn, release, press))) continue;
                var rows = new FrameInput[Math.Min(limit, press + tail)];
                for (int i = 0; i < rows.Length; i++)
                {
                    // Leave the overlap promptly, then brake with neutral
                    // while rising beside the same wall. Re-enter with a new
                    // Jump press so the game's ground check decides the result.
                    rows[i] = new FrameInput { X = i < timing.Exit ? -side : i < timing.Turn ? 0 : side, Y = y,
                        Held = i >= press || i < release ? Buttons.Jump : Buttons.None };
                }
                yield return rows;
            }
        }

        private static FrameInput[] TurnAndJump(int turn, float y, int lead, int release, int hold, int limit)
        {
            var rows = new FrameInput[Math.Min(limit, lead + release + hold)];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = new FrameInput { X = i < lead ? -turn : turn, Y = y,
                    Held = i < lead + release ? Buttons.None : Buttons.Jump };
            return rows;
        }
    }
}
