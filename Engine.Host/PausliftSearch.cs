using System;
using System.Collections.Generic;
using System.Threading;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using UnityEngine;

// All approach, freeze, pause and resume inputs are run through the same game
// methods as a normal rollout. The planner never assigns a pose or a timer.
internal sealed partial class EngineSearchSimulation
{
    private enum LiftEntry { Drop, TurnBack, ReverseSuper, Cling }

    public FrameInput[][] PausliftInputs(int remaining, Func<bool> stop)
    {
        var p = _simulation.Player;
        if (!_job.Options.TryPauslifts || remaining < 5 || stop() || _cancel() || VmanScript.isCurrentlyVman ||
            !p.dashUnlocked || p.airDashesLeft < 1 || p.dashActive || (int)p.cutsceneMode != 0 ||
            p.pauseMenu.menuOpen || p.GamePaused || Time.timeScale <= 0 || (bool)_dead.GetValue(p))
            return Array.Empty<FrameInput[]>();

        bool jump = (_job.Options.Abilities & SearchAbilities.Jump) != 0;
        bool cling = p.wallJumpUnlocked && (_job.Options.Abilities & SearchAbilities.WallJump) != 0;
        if (p.onGround && !jump) return Array.Empty<FrameInput[]>();
        int mask = ((LayerMask)GroundLayers.GetValue(p)).value;
        Vector2 start = p.transform.position;
        int fps = _job.Fps;
        var body = _simulation.Physics.PlayerBody();
        float speed = body.vx;
        var savedHistory = _historyValid;
        var previous = PreviousSearchInput();
        IGTAP.EngineSim.StudioSnapshot root = null;
        List<FrameInput[]> successes = null;
        var target = WallclipGoal();

        try
        {
            for (int side = -1; side <= 1; side += 2)
            {
                if (stop()) break;
                if (root != null) _simulation.RestoreStudioState(root);
                float range = p.onGround ? 270 : Math.Abs(speed) >= 875 ? 190 : 75;
                var hit = _simulation.Physics.Raycast(start, new Vector2(side, 0), range, mask);
                if (hit.collider == null || hit.collider.isTrigger || Math.Abs(hit.normal.x) < .9f) continue;
                float gap = side * (hit.point.x - start.x);
                bool back = p.facingRight != (side > 0);
                bool onWall = p.OnWall;
                bool launch = p.onGround;
                bool fast = speed * side >= 875;
                bool near = gap <= 38;
                // Keep distant setups sparse. Reserve dense trials for the actual contact.
                if (!near && _simulation.StudioFrame != 0 && _simulation.StudioPus % 3 != 0) continue;
                if (launch && gap < 28) continue;
                root ??= _simulation.CaptureStudioState();
                if (launch)
                {
                    Try(LiftEntry.ReverseSuper, 0);
                    if (cling && gap > 70) Try(LiftEntry.Cling, 0);
                }
                else
                {
                    if (near && back) Try(LiftEntry.Drop, 0);
                    if (near && (back || onWall)) Try(LiftEntry.Drop, 1);
                    if (!back || !near) Try(LiftEntry.TurnBack, 0);
                    if (cling && (fast || near)) Try(LiftEntry.Cling, 0);
                }

                void Try(LiftEntry entry, int delay)
                {
                    if (stop() || _cancel()) return;
                    _simulation.RestoreStudioState(root);
                    Interlocked.Increment(ref _job.PausliftTrials);
                    var rows = new List<FrameInput>(64);
                    var prior = previous;
                    bool Step(int x = 0, Buttons button = Buttons.None)
                    {
                        if (rows.Count >= remaining || stop() || _cancel()) return false;
                        var input = new FrameInput { X = x, Held = button };
                        if (!StepNative(input, prior, _job.Options.Abilities, out _)) return false;
                        rows.Add(input);
                        prior = input;
                        return true;
                    }
                    bool Until(Func<bool> done, int direction, int pus)
                    {
                        int bound = Math.Min(remaining, rows.Count + (int)Math.Ceiling((pus * .02 + .085) * fps) + 2);
                        int limit = _simulation.StudioPus + pus;
                        while (!done())
                            if (rows.Count >= bound || _simulation.StudioPus >= limit || !Step(direction)) return false;
                        return true;
                    }
                    bool FaceAway() => p.facingRight != (side > 0);
                    float Gap() => (hit.point.x - p.transform.position.x) * side;
                    bool Ready() => !p.onGround && FaceAway() && Gap() <= 33 && Gap() >= -14;
                    if (entry == LiftEntry.ReverseSuper || entry == LiftEntry.Cling && launch)
                    {
                        int launchDir = entry == LiftEntry.ReverseSuper ? -side : side;
                        if (!Until(() => p.facingRight == (launchDir > 0), launchDir, 3)) return;
                        if (prior.Down(Buttons.Dash) && !Step(launchDir)) return;
                        if (!Step(launchDir, Buttons.Dash) || !Until(() => p.dashActive, launchDir, 3)) return;
                        if (!Until(() => Time.timeScale > 0, side, 2)) return;
                        if (!Step(side, Buttons.Jump) || !Until(() => !p.onGround && !p.dashActive, side, 5)) return;
                        if (entry == LiftEntry.ReverseSuper && !Until(Ready, 0, 17)) return;
                    }
                    if (entry == LiftEntry.Cling)
                    {
                        if (!Until(() => p.OnWall && !p.onGround, side, 15) || !Step()) return;
                    }
                    if (entry == LiftEntry.TurnBack)
                    {
                        if (!near && !Until(() => Gap() <= 40, side, 6)) return;
                        int pu = _simulation.StudioPus;
                        if (!Until(() => _simulation.StudioPus > pu, 0, 1)) return;
                        if (!Until(FaceAway, -side, 3)) return;
                    }
                    if (delay != 0)
                    {
                        int pu = _simulation.StudioPus;
                        if (!Until(() => _simulation.StudioPus >= pu + delay, 0, delay)) return;
                    }
                    if (p.airDashesLeft < 1 || p.dashActive || p.onGround) return;
                    if (prior.Down(Buttons.Dash) && !Step()) return;
                    if (!Step(0, Buttons.Dash) || !Until(() => p.dashActive, 0, 3)) return;
                    if (!Until(() => Time.timeScale > 0, side, 2)) return;

                    // Input updates run after physics. Aim during the actual unscaled
                    // freeze, then hit Menu on the first frame containing a PU.
                    int wait = FrameTiming.FramesUntilPu(_simulation.StudioPhase, fps, Time.timeScale);
                    if (wait < 1) return;
                    for (int i = 1; i < wait; i++) if (!Step(side)) return;
                    float before = p.transform.position.y;
                    if (!Step(side, Buttons.Menu) || !p.pauseMenu.menuOpen) return;
                    int lifts = 0, atTarget = -1;
                    float height = p.transform.position.y;
                    int limit = Math.Min(128, remaining - rows.Count - 1);
                    for (int i = 0; i < limit; i++)
                    {
                        if (!Step() || !p.pauseMenu.menuOpen) return;
                        float next = p.transform.position.y;
                        if (next - height < 1)
                        {
                            if (lifts > 0 || i > 0) break;
                        }
                        else lifts++;
                        height = next;
                        if (atTarget < 0 && target.Rise > 0 && height >= start.y + target.Rise - target.Radius)
                            atTarget = rows.Count;
                    }
                    if (lifts == 0 || height - before < 20 || !Step(0, Buttons.Menu) || p.pauseMenu.menuOpen) return;
                    successes ??= new List<FrameInput[]>();
                    successes.Add(rows.ToArray());
                    // Also let the solver leave early at an intermediate target.
                    // Both versions are replayed from the unmodified parent.
                    if (atTarget >= 0 && atTarget + 1 < rows.Count)
                    {
                        var shorter = rows.GetRange(0, atTarget);
                        shorter.Add(new FrameInput { Held = Buttons.Menu });
                        successes.Add(shorter.ToArray());
                    }
                }
            }
        }
        finally
        {
            if (root != null) _simulation.RestoreStudioState(root);
            _historyValid = savedHistory;
        }
        return successes?.ToArray() ?? Array.Empty<FrameInput[]>();
    }
}
