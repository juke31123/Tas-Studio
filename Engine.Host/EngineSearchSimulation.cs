using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Text.Json;
using IGTAP.EngineSim;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.Core.Simulation;
using Igtap.Tas.Runtime;
using UnityEngine;
using ClimbEntry = Igtap.Tas.Core.Search.WallclipInputs.ClimbEntry;

internal sealed partial class EngineSearchSimulation : IBranchSearchSimulation, IWallclipSearchSimulation, IBoxSearchSimulation, IPausliftSearchSimulation, IMomentumSearchSimulation
{
    // Nodes shared by a beam contain immutable input history, not another
    // worker's engine objects. Each worker reconstructs/caches its own states.
    private sealed class History
    {
        public readonly History Parent;
        public readonly FrameInput Input;
        public readonly int Depth;
        public readonly string Owner;
        public History(History parent,FrameInput input,string owner) { Parent=parent; Input=input; Owner=owner; Depth=(parent?.Depth ?? 0)+1; }
    }
    private readonly SearchJob _job;
    private readonly Simulation _simulation;
    private readonly StudioSnapshot _root;
    private sealed class Branch
    {
        internal EngineSearchSimulation Owner;
        internal History History;
        internal StudioSnapshot Snapshot;
        internal long Bytes;
        internal LinkedListNode<Branch> Link;
    }
    private readonly long _cacheBudget;
    private readonly Dictionary<History,Branch> _cache=new Dictionary<History,Branch>();
    private readonly LinkedList<Branch> _lru=new LinkedList<Branch>();
    private readonly int _ownerThread = Thread.CurrentThread.ManagedThreadId;
    private Branch _rootBranch;
    private FrameInput _rootPrevious;
    private bool _historyValid = true, _branchMode;
    private long _cacheBytes, _cacheHits, _cacheReplays, _replayFrames, _replayPus;
    private readonly Func<bool> _cancel;
    private static readonly FieldInfo JumpBuffer = Field("jumpBuffer"), JumpCut = Field("jumpCutBuffer"), DashBuffer = Field("dashBuffer"),
        RecentJump = Field("recentlyJumped"), WallCoyote = Field("wallCoyoteFrames"), DashFrames = Field("dashFramesRemaining"),
        NormalJump = Field("MostRecentUpwardsMoveWasNormalJump"), DashBounce = Field("DashBounceFrames"), CanHyper = Field("canHyper"),
        DashDirection = Field("dashDirection"), PlatformCoyote = Field("movingPlatformCoyote"), FinalCling = Field("isFinalWallClingActive");
    private static FieldInfo Field(string name) => typeof(Movement).GetField(name, BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic)
        ?? throw new MissingFieldException("Movement", name);
    private readonly FieldInfo _dead=typeof(Movement).GetField("isDead",BindingFlags.Instance|BindingFlags.NonPublic);
    private History _history;
    private AbilityResources _resources;
    private bool _observing;
    private string _policyFailure;
    private MotionVector _zonePosition;
    private int _beforeOrbDashes, _beforeOrbJumps;
    private static readonly FieldInfo GroundLayers = Field("groundRaycastLayer");
    public SearchState State { get; private set; }
    internal Simulation Native => _simulation;

    internal float HorizontalTarget() => _job.Options.MaintainMomentum
        ? MomentumPolicy.HorizontalTarget(_job.Options, _job.Parameters, _simulation.Player.dashUnlocked, _simulation.Player.omniDashUnlocked)
        : 0;

    public FrameInput[][] MomentumInputs(int framesRemaining, SearchCheckpoint target, bool start, Func<bool> stop)
    {
        var p = _simulation.Player;
        if (!MomentumPolicy.CanTryLaunch(_job.Options) || !p.dashUnlocked ||
            p.airDashesLeft <= 0 || p.dashCooldown > .02f || p.OnWall || p.dashActive ||
            (int)p.cutsceneMode != 0 || p.pauseMenu.menuOpen || Time.timeScale <= 0 ||
            (_simulation.StudioHeldButtons & (int)(Buttons.Dash | Buttons.Dash2)) != 0 ||
            framesRemaining < _job.Fps / 10) return Array.Empty<FrameInput[]>();

        var body = _simulation.Physics.PlayerBody();
        bool omni = p.omniDashUnlocked && MomentumPolicy.CanTryBounces(_job.Options);
        float dx = target.X - (body.px - _simulation.WorldOriginInScene.x);
        int side = Math.Sign(dx);
        if (p.onGround)
        {
            // Don't replace a faster incoming boost with a slower super.
            if (Math.Abs(dx) < 40 || side * p.momentum.x >= 900 ||
                (!start && (_simulation.StudioPus % 5 != 0 || Math.Abs(body.vx) < 300))) return Array.Empty<FrameInput[]>();
            var launch = MomentumPolicy.Super(_job.Fps, framesRemaining, side);
            if (launch.Length == 0) return Array.Empty<FrameInput[]>();
            if (omni && start && Math.Abs(dx) >= 300 && framesRemaining >= _job.Fps / 3)
            {
                var chain = BounceChain(side, framesRemaining, Math.Abs(dx), stop);
                if (chain.Length > 0) return new[] { launch, chain };
            }
            return new[] { launch };
        }
        if (!omni) return Array.Empty<FrameInput[]>();
        if (Math.Abs(body.vx) < 300) return Array.Empty<FrameInput[]>();
        // A ray only proposes timing. Every input still goes through Movement,
        // collisions, ability restrictions, checkpoint and hazard checks.
        int layers = ((LayerMask)GroundLayers.GetValue(p)).value;
        RaycastHit2D Floor(float x) => _simulation.Physics.Raycast(new Vector2(x, body.py), new Vector2(0, -1), 270, layers);
        bool Solid(RaycastHit2D floor) => floor.collider != null && !floor.collider.isTrigger && floor.normal.y >= .65f;
        var hit = Floor(body.px);
        // The leading foot can land on a platform before the pivot is over it.
        if (!Solid(hit)) hit = Floor(body.px + Math.Sign(body.vx) * 20);
        if (!Solid(hit)) return Array.Empty<FrameInput[]>();
        var trials = MomentumPolicy.Trials(_job.Fps, framesRemaining, body.vx, p.momentum.x, hit.distance, _job.Parameters.DashSpeed * 10);
        if (side * p.momentum.x >= 900 && side * body.vx > 0 &&
            (start || p.dashCooldown >= 0) && framesRemaining >= _job.Fps / 5)
        {
            // One linked continuation from an airborne start. Later expansions
            // only probe one landing at the first available cooldown tick.
            var chain = BounceChain(side, start ? framesRemaining : Math.Min(framesRemaining, _job.Fps / 2),
                Math.Abs(dx), stop);
            if (chain.Length > 0) return trials.Append(chain).ToArray();
        }
        return trials;
    }

    // Generate an ordinary input sequence on a private branch. Observe actual
    // PUs (including freezes) instead of assuming a fixed render-frame delay.
    // Both solvers replay and validate the returned inputs from the parent.
    private FrameInput[] BounceChain(int side, int remaining, float distance, Func<bool> stop)
    {
        var snapshot = _simulation.CaptureStudioState();
        bool valid = _historyValid;
        var priorResources = _resources;
        var previous = PreviousSearchInput();
        var player = _simulation.Player;
        float startX = WorldPosition().X;
        int limit = Math.Min(remaining, _job.Fps * 7);
        var rows = new List<FrameInput>(Math.Min(limit, 128));
        bool Tick(int x, Buttons held = 0, int y = 0)
        {
            var row = new FrameInput { X = side * x, Y = y, Held = held };
            int before = _simulation.StudioPus;
            do
            {
                if (rows.Count >= limit || (rows.Count % 16 == 0 && stop()) ||
                    !StepNative(row, previous, _job.Options.Abilities, out _)) return false;
                previous = row;
                rows.Add(row);
            } while (_simulation.StudioPus == before);
            return (WorldPosition().X - startX) * side < distance;
        }
        try
        {
            if (player.onGround)
            {
                if (previous.Down(Buttons.Jump) && !Tick(1)) return Array.Empty<FrameInput>();
                for (int i = 0; i < 3; i++)
                    if (!Tick(1, Buttons.Jump)) return Array.Empty<FrameInput>();
                if (player.onGround || !Tick(1, Buttons.Dash, -1)) return Array.Empty<FrameInput>();
                for (int i = 0; i < 14 && player.momentum.x * side < 900; i++)
                    if (!Tick(1, player.onGround ? Buttons.Jump : 0, -1)) return rows.ToArray();
            }
            while (rows.Count < limit && player.momentum.x * side >= 900)
            {
                int wait = 0;
                while (player.dashActive || player.dashCooldown >= FrameTiming.NativePuSeconds - .00001f)
                    if (++wait > 20 || !Tick(1, previous.Held & Buttons.Jump)) return rows.ToArray();
                if (player.onGround || player.airDashesLeft == 0 || player.OnWall) break;
                if (!Tick(0, Buttons.Dash, -1)) break;
                for (int i = 0; i < 12 && !player.onGround; i++)
                    if (!Tick(1)) return rows.ToArray();
                if (!player.onGround || (int)DashBounce.GetValue(player) <= 0) break;

                // Delay Jump to the last bounce PU. The cooldown ticks down
                // while grounded, shortening the next climb and descent.
                // Once horizontal speed alone hits the cap, ride out the
                // protected ground frames instead of converting speed to Y.
                bool coast = side * _simulation.Physics.PlayerBody().vx >= MomentumPolicy.HorizontalLimit - .1f;
                while ((int)DashBounce.GetValue(player) > 2)
                    if (!Tick(1)) return rows.ToArray();
                if (coast) { Tick(1); break; }
                if (!Tick(1, Buttons.Jump)) break;
                if (player.onGround && (int)DashBounce.GetValue(player) > 0 && !Tick(1, Buttons.Jump)) break;
                if (player.onGround || player.momentum.y <= 0) break;
            }
            return rows.ToArray();
        }
        finally
        {
            _simulation.RestoreStudioState(snapshot);
            _historyValid = valid;
            _resources = priorResources;
        }
    }

    public FrameInput[][] WallclipInputs(int framesRemaining)
    {
        var player = _simulation.Player;
        float scale = UnityEngine.Time.timeScale;
        if (framesRemaining < 2 || player.dashActive || (int)player.cutsceneMode != 0 ||
            scale <= 0 || (bool)_dead.GetValue(player)) return Array.Empty<FrameInput[]>();

        var layers = ((LayerMask)GroundLayers.GetValue(player)).value;
        Vector2 position = player.transform.position;
        bool launch = player.onGround;
        bool heldJump = (_simulation.StudioHeldButtons & (int)(Buttons.Jump | Buttons.Jump2)) != 0;
        bool preserveAscent = heldJump || (!launch && (bool)JumpCut.GetValue(player));
        bool justJumped = !launch && (bool)RecentJump.GetValue(player) && (bool)NormalJump.GetValue(player);
        float upwardSpeed = launch ? player.jumpForce : Math.Max(0, player.Velocity.y);
        float gravity = Math.Max(1f, player.gravity);
        float apex = Math.Min(280f, upwardSpeed * upwardSpeed * FrameTiming.NativePuSeconds / (2 * gravity));
        int lateTurn = (int)Math.Ceiling(Math.Max(0, upwardSpeed - 185f) / gravity);
        double phase = _simulation.StudioPhase;
        int fps = _job.Fps;
        const float setupRange = 160f;
        List<FrameInput[]> trials = null;
        for (int side = -1; side <= 1; side += 2)
        {
            RaycastHit2D TraceWall(float height, float range)
            {
                var hit = _simulation.Physics.Raycast(position + new Vector2(0, height), new Vector2(side, 0), range, layers);
                return hit.collider != null && !hit.collider.isTrigger && Math.Abs(hit.normal.x) >= .9f
                    ? hit : default;
            }
            float WallAt(float height, float range = setupRange)
            {
                var hit = TraceWall(height, range);
                return hit.collider != null ? hit.distance : float.PositiveInfinity;
            }
            var lower = TraceWall(-18f, setupRange);
            var upper = TraceWall(8f, setupRange);
            var wall = lower.collider != null && (upper.collider == null || lower.distance <= upper.distance) ? lower : upper;
            float gap = wall.collider != null ? wall.distance : float.PositiveInfinity;
            float progressPerPu = Math.Max(1f, Math.Max(side * player.Velocity.x, player.runSpeed * 6f) * FrameTiming.NativePuSeconds);
            if (!launch && gap <= 28f)
            {
                trials ??= new List<FrameInput[]>();
                // A zero-distance ray starts inside terrain and supplies no face.
                var wallBody = wall.collider.attachedRigidbody;
                float? wallX = gap > 0 && (wallBody == null || wallBody.bodyType == RigidbodyType2D.Static) && side * wall.normal.x <= -.99f
                    ? wall.point.x - _simulation.WorldOriginInScene.x : (float?)null;
                if (wallX.HasValue && gap <= 25f && !player.OnWall && player.Velocity.y > 0 &&
                    (bool)NormalJump.GetValue(player))
                {
                    // The front ground ray reaches 25 units. Keep the extra
                    // coasting trials local to a usable face on either side.
                    bool facingAway = player.facingRight != (side > 0);
                    bool pending = !facingAway && player.Velocity.y < 200f && (bool)JumpBuffer.GetValue(player) &&
                        (FrameTiming.FramesUntilPu(phase, fps, scale) > 1 || side * _simulation.StudioStickX < 0);
                    float brake = player.runSpeed * 10 / Math.Max(1, _job.Parameters.FramesToTopSpeed);
                    if (pending || facingAway && Math.Abs(player.Velocity.x) < brake && (preserveAscent || player.Velocity.y < 200f))
                    {
                        var entry = pending ? ClimbEntry.JumpBuffered :
                            side * _simulation.StudioStickX > 0 ? ClimbEntry.TurningIn : ClimbEntry.Aligned;
                        var goal = WallclipGoal();
                        float rise = goal.DistanceX <= goal.Radius + _job.HalfWidth ? goal.Rise - goal.Radius : 0;
                        trials.AddRange(Igtap.Tas.Core.Search.WallclipInputs.Climb(side, player.MoveAxis.y,
                            heldJump, fps, phase, scale, player.Velocity.y, player.jumpForce, gravity, framesRemaining,
                            entry, rise));
                    }
                }
                if (justJumped && player.Velocity.y > 0)
                {
                    var reclips = ReclipInputs(side, player.MoveAxis.y, heldJump, framesRemaining).ToList();
                    if (wallX.HasValue && player.Velocity.y >= .9f * player.jumpForce && reclips.Count > 1)
                        RankReclips(reclips, _simulation.CaptureStudioState(), PreviousSearchInput(), side, wallX.Value, -1, scale);
                    trials.AddRange(reclips);
                }
                var direct = Igtap.Tas.Core.Search.WallclipInputs.ForWall(side, player.facingRight, player.MoveAxis.y,
                    fps, phase, scale, framesRemaining).ToArray();
                trials.AddRange(direct);
                if (_job.WallclipTime != null && direct.Length > 0)
                    ConsiderWallclipTime(apex, player.jumpForce, gravity, setupRange);
                if (!justJumped && !player.OnWall && player.Velocity.y <= 220f &&
                    framesRemaining >= Math.Max(8, fps / 12))
                    AddLinkedWallclips(trials, direct, side, framesRemaining, wallX, scale);
            }

            if (gap > 28f && apex > 45f && framesRemaining >= 8)
            {
                // Look back from across the obstruction. A face on the far
                // side can be approached below an overhang and clipped from
                // that side during the ascent.
                var far = position + new Vector2(side * setupRange, apex);
                var hit = _simulation.Physics.Raycast(far, new Vector2(-side, 0), setupRange, layers);
                float alignment = setupRange - hit.distance + 23f;
                if (hit.collider != null && !hit.collider.isTrigger && side * hit.normal.x >= .9f &&
                    hit.distance > 23f && alignment > 24f)
                {
                    int travel = BrakeAtWall(alignment, side * player.Velocity.x, player.runSpeed * 10f,
                        _job.Parameters.FramesToTopSpeed);
                    if (travel <= 18)
                    {
                        trials ??= new List<FrameInput[]>();
                        trials.AddRange(Igtap.Tas.Core.Search.WallclipInputs.CrossUnder(side, launch, preserveAscent,
                            fps, phase, scale, travel, Math.Max(1, lateTurn), framesRemaining));
                    }
                }
            }

            // A wall above the player can be a viable jump target even when
            // neither current-height ray hits. Probe within the jump's reach.
            float setupGap = gap;
            float height = 0;
            if (float.IsPositiveInfinity(setupGap) && apex > 16 && framesRemaining >= 8)
                for (int probe = 1; probe <= 3 && float.IsPositiveInfinity(setupGap); probe++)
                {
                    height = apex * probe / 3;
                    setupGap = WallAt(height);
                }
            if (!float.IsPositiveInfinity(setupGap))
            {
                int travel = (int)Math.Ceiling(Math.Max(0, setupGap - 24f) / progressPerPu);
                if (travel <= 18)
                {
                    // Time to rise from the current position to the detected face.
                    float lift = Math.Max(0, height - 18f);
                    float speedAtWall = (float)Math.Sqrt(Math.Max(0, upwardSpeed * upwardSpeed - 2 * gravity * lift / FrameTiming.NativePuSeconds));
                    int rise = lift == 0 ? 0 : (int)Math.Ceiling(2 * lift / ((upwardSpeed + speedAtWall) * FrameTiming.NativePuSeconds));
                    trials ??= new List<FrameInput[]>();
                    trials.AddRange(Igtap.Tas.Core.Search.WallclipInputs.Setups(side, launch, preserveAscent,
                        fps, phase, scale, travel, rise, lateTurn, framesRemaining));
                }
            }

            if (launch) continue;
            // Keep the existing near-apex timing variations for airborne approaches.
            float approachGap = gap <= 100f ? gap : float.PositiveInfinity;
            if (approachGap > 28f && upwardSpeed > 100 && framesRemaining >= 8)
            {
                float lift = Math.Min(72f, apex);
                var middle = TraceWall(lift * .55f, 100f);
                var high = TraceWall(lift, 100f);
                var overhead = middle.collider != null && (high.collider == null || middle.distance <= high.distance) ? middle : high;
                if (overhead.collider != null)
                {
                    approachGap = Math.Min(approachGap, overhead.distance);
                    // The player's back can already be aligned just BELOW the
                    // wall. Offer the linked climb now, before beam pruning
                    // discards this approach. Reuse the two existing rays.
                    if (overhead.distance > 0 && overhead.distance <= 25f && side * overhead.normal.x <= -.99f &&
                        player.facingRight != (side > 0) && !player.OnWall && heldJump &&
                        upwardSpeed > 200 && upwardSpeed < 580 && (bool)NormalJump.GetValue(player) &&
                        Math.Abs(player.Velocity.x) < player.runSpeed * 10 / Math.Max(1, _job.Parameters.FramesToTopSpeed) &&
                        (overhead.collider.attachedRigidbody == null || overhead.collider.attachedRigidbody.bodyType == RigidbodyType2D.Static))
                    {
                        var goal = WallclipGoal();
                        if (goal.DistanceX <= goal.Radius + _job.HalfWidth && goal.Rise > goal.Radius + apex)
                        {
                            trials ??= new List<FrameInput[]>();
                            trials.AddRange(Igtap.Tas.Core.Search.WallclipInputs.Climb(side, player.MoveAxis.y,
                                heldJump, fps, phase, scale, upwardSpeed, player.jumpForce, gravity, framesRemaining,
                                ClimbEntry.Aligned, goal.Rise - goal.Radius, approaching: true));
                        }
                    }
                }
            }
            if (float.IsPositiveInfinity(approachGap)) continue;
            int approachTravel = (int)Math.Ceiling(Math.Max(0, approachGap - 24f) / progressPerPu);
            if (approachTravel <= 12 && lateTurn <= 16)
            {
                trials ??= new List<FrameInput[]>();
                trials.AddRange(Igtap.Tas.Core.Search.WallclipInputs.Approach(side, player.facingRight, player.MoveAxis.y,
                    preserveAscent, fps, phase, scale, approachTravel, lateTurn, framesRemaining));
            }
        }
        return trials?.ToArray() ?? Array.Empty<FrameInput[]>();
    }

    private (int Index, float DistanceX, float Rise, float Radius) WallclipGoal()
    {
        int checkpoint = Math.Max(State.Checkpoint, _simulation.StudioCheckpoint);
        var options = _job.Options;
        if (checkpoint >= Math.Max(1, options.Checkpoints.Length)) return default;
        var goal = options.Checkpoints.Length == 0 ? null : options.Checkpoints[checkpoint];
        var position = WorldPosition();
        return (checkpoint, Math.Abs((goal?.X ?? options.GoalX) - position.X),
            (goal?.Y ?? options.GoalY) - position.Y, goal?.Radius ?? options.GoalRadius);
    }

    private void ConsiderWallclipTime(float ascent, float jumpForce, float gravity, float lateralRange)
    {
        var goal = WallclipGoal();
        // The native wall rays already found a face reachable by a real
        // turn-and-jump trial. Estimate whether it can help at this point.
        float jumpRise = jumpForce * jumpForce * FrameTiming.NativePuSeconds / (2 * gravity);
        if (goal.Rise > 0 && goal.Rise <= ascent + 2 * jumpRise + goal.Radius &&
            goal.DistanceX <= lateralRange + goal.Radius)
            _job.WallclipTime.Consider(goal.Index);
    }

    private IEnumerable<FrameInput[]> ReclipInputs(int side, float y, bool heldJump, int remaining, bool turnOnTakeoff = false)
    {
        var player = _simulation.Player;
        float acceleration = Math.Max(1, player.runSpeed * 10 / Math.Max(1, _job.Parameters.FramesToTopSpeed));
        float gravity = Math.Max(1, player.gravity);
        int escapePus = Math.Min(6, Math.Max(1, 1 + (int)(side * player.Velocity.x / (2 * acceleration))));
        int cutPus = Math.Max(1, 1 + (int)Math.Ceiling((player.Velocity.y - 580f) / gravity));
        int apexPus = Math.Max(1, (int)Math.Ceiling((player.Velocity.y - 200f) / gravity));
        return Igtap.Tas.Core.Search.WallclipInputs.Reclip(side, y, heldJump, _job.Fps,
            _simulation.StudioPhase, UnityEngine.Time.timeScale, escapePus, cutPus, apexPus, remaining,
            facingAway: turnOnTakeoff || player.facingRight != (side > 0));
    }

    private FrameInput PreviousSearchInput() => new FrameInput { Held = (Buttons)_simulation.StudioHeldButtons };

    private void AddLinkedWallclips(List<FrameInput[]> trials, FrameInput[][] direct, int side, int remaining, float? wallX, float scale)
    {
        // Build continuations from an actual jump frame. A search archive may
        // otherwise keep only a later sample, after contact has pushed us away.
        if (direct.Length == 0 || _cancel()) return;
        var player = _simulation.Player;
        float startX = _simulation.Physics.PlayerBody().px;
        var snapshot = _simulation.CaptureStudioState();
        bool historyValid = _historyValid;
        var prior = PreviousSearchInput();
        try
        {
            for (int attempt = 0; attempt < Math.Min(2, direct.Length); attempt++)
            {
                if (attempt != 0) _simulation.RestoreStudioState(snapshot);
                var rows = direct[attempt];
                var previous = prior;
                for (int i = 0; i < Math.Min(rows.Length, remaining - 3); i++)
                {
                    float before = player.Velocity.y;
                    if (!StepNative(rows[i], previous, _job.Options.Abilities, out _)) break;
                    previous = rows[i];
                    if (Math.Abs(_simulation.Physics.PlayerBody().px - startX) > 10f) break;
                    if (player.Velocity.y - before < player.jumpForce * .4f ||
                        !(bool)NormalJump.GetValue(player) || !(bool)RecentJump.GetValue(player)) continue;
                    int variation = 0;
                    var linkedTrials = new List<FrameInput[]>();
                    FrameInput[] earlierTurn = null;
                    foreach (var reclip in ReclipInputs(side, previous.Y, previous.Down(Buttons.Jump), remaining - i - 1,
                        turnOnTakeoff: true))
                    {
                        var linked = new FrameInput[i + 1 + reclip.Length];
                        Array.Copy(rows, linked, i + 1);
                        Array.Copy(reclip, 0, linked, i + 1, reclip.Length);
                        // The jump PU ran before this frame's input update.
                        // A neutral continuation can use that very input
                        // update to turn out before the next PU pushes us away.
                        bool exitEarly = variation++ % 2 == 0;
                        if (reclip[0].X == 0 ? player.facingRight == (side > 0) : exitEarly)
                            linked[i].X = -side;
                        linkedTrials.Add(linked);
                        if (wallX.HasValue && i > 0 && earlierTurn == null && reclip[0].X == 0 &&
                            linked[i].X == -side && linked[i - 1].X != -side)
                        {
                            earlierTurn = (FrameInput[])linked.Clone();
                            earlierTurn[i - 1].X = -side;
                            earlierTurn[i].X = 0;
                        }
                    }
                    if (wallX.HasValue && linkedTrials.Count > 1)
                        RankReclips(linkedTrials, snapshot, prior, side, wallX.Value, i, scale, earlierTurn);
                    trials.AddRange(linkedTrials);
                    return;
                }
            }
        }
        finally
        {
            _simulation.RestoreStudioState(snapshot);
            _historyValid = historyValid;
        }
    }

    private void RankReclips(List<FrameInput[]> trials, StudioSnapshot root, FrameInput prior, int side, float wallX,
        int takeoffFrame, float scale, FrameInput[] earlierTurn = null)
    {
        // Compare the first few PUs of coasting. Prefixes shared by several
        // return timings need only one rollout.
        int sampleFrames = Math.Min(24, (int)Math.Ceiling(2 * FrameTiming.PuSeconds * _job.Fps / scale) + 2);
        int end = takeoffFrame + 1 + sampleFrames;
        var scored = new List<(FrameInput[] Rows, float Cost)>();
        var player = _simulation.Player;
        var observer = _simulation.StudioSample;
        bool historyValid = _historyValid;
        float score = 0;
        int frame = 0, samples = 0;
        bool jumped = false;
        void Sample(int pu, string phase)
        {
            observer?.Invoke(pu, phase);
            if (phase != "after-pu" || frame <= takeoffFrame || !jumped) return;
            var body = _simulation.Physics.PlayerBody();
            float edge = _simulation.Physics.StudioPlayerColliderEdge(side) - _simulation.WorldOriginInScene.x;
            score = Math.Max(score, Igtap.Tas.Core.Search.WallclipInputs.ClearanceCost(side, wallX, edge, body.vx));
            samples++;
        }
        bool SamePrefix(FrameInput[] a, FrameInput[] b)
        {
            for (int i = 0; i < end; i++)
                if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Held != b[i].Held) return false;
            return true;
        }
        bool CanProbe(FrameInput[] rows)
        {
            if (rows.Length <= end) return false;
            for (int i = takeoffFrame + 1; i < end; i++)
                if (rows[i].X == side) return false;
            return true;
        }
        float Probe(FrameInput[] rows)
        {
            if (!CanProbe(rows) || _cancel()) return float.PositiveInfinity;
            foreach (var prefix in scored)
                if (SamePrefix(rows, prefix.Rows)) return prefix.Cost;
            _simulation.RestoreStudioState(root);
            var previous = prior;
            score = 0;
            samples = 0;
            jumped = takeoffFrame < 0;
            for (frame = 0; frame < end; frame++)
            {
                float before = player.Velocity.y;
                if (!StepNative(rows[frame], previous, _job.Options.Abilities, out _)) return float.PositiveInfinity;
                if (!jumped && player.Velocity.y - before >= player.jumpForce * .4f &&
                    (bool)NormalJump.GetValue(player) && (bool)RecentJump.GetValue(player)) jumped = true;
                previous = rows[frame];
            }
            return samples > 0 && player.facingRight != (side > 0) ? score : float.PositiveInfinity;
        }
        try
        {
            _simulation.StudioSample = Sample;
            foreach (var rows in trials)
                if (CanProbe(rows)) scored.Add((rows, Probe(rows)));
            if (earlierTurn != null)
            {
                float cost = Probe(earlierTurn);
                if (!float.IsPositiveInfinity(cost))
                {
                    scored.Add((earlierTurn, cost));
                    trials.Add(earlierTurn);
                }
            }
        }
        finally
        {
            _simulation.StudioSample = observer;
            _simulation.RestoreStudioState(root);
            _historyValid = historyValid;
        }
        // Try the closest paths first while retaining all existing timings.
        var priority = scored.Where(row => !float.IsPositiveInfinity(row.Cost))
            .OrderBy(row => row.Cost).Select(row => row.Rows).ToArray();
        foreach (var rows in priority) trials.Remove(rows);
        trials.InsertRange(0, priority);
    }

    private static int BrakeAtWall(float distance, float velocity, float speed, float framesToTopSpeed)
    {
        float acceleration = Math.Max(1, speed / Math.Max(1, framesToTopSpeed));
        float estimate = 0;
        for (int pu = 1; pu <= 18; pu++)
        {
            velocity = Math.Min(speed, velocity + acceleration * (velocity < -acceleration ? 2 : 1));
            estimate += velocity * FrameTiming.NativePuSeconds;
            int brakePus = Math.Max(0, (int)Math.Floor(velocity / acceleration) - 1);
            float braking = brakePus * (velocity - acceleration * (brakePus + 1) / 2) * FrameTiming.NativePuSeconds;
            if (estimate + braking >= distance - speed * FrameTiming.NativePuSeconds / 2) return pu;
        }
        return int.MaxValue;
    }
    internal PlayerActionAvailability PreviewActions()
    {
        var p=_simulation.Player;
        var motion=State.Player;
        return PlayerActionAvailability.Evaluate(motion,new MovementParameters {
            DoubleJumpUnlocked=p.doubleJumpUnlocked,DashUnlocked=p.dashUnlocked,
            MaxWallCoyoteFrames=p.maxWallCoyoteFrames,WallJumpLockFrames=p.wallJumpMovementLockFrames
        },new PlayerActionContext {MenuOpen=p.pauseMenu==null || p.pauseMenu.menuOpen,GamePaused=p.GamePaused,
            WallJumpUnlocked=p.wallJumpUnlocked,WallJumps=p.wallJumpsLeft,CanHyper=(bool)CanHyper.GetValue(p)});
    }
    internal int NativePhysicsResiduals {get;private set;}
    internal int RenderRoundingSamples {get;private set;}
    internal int RecoveredContactSamples {get;private set;}
    internal int AdditionalVelocityResiduals {get;private set;}
    public SearchCacheStatistics CacheStatistics => new SearchCacheStatistics(_cacheHits,_cacheReplays,_replayFrames,_cacheBytes,_replayPus);
    public EngineSearchSimulation(SearchJob job,string directory,SimulationTrace prefix,Func<bool> cancel,long cacheBudget=64L*1024*1024)
    {
        if(cacheBudget<0) throw new ArgumentOutOfRangeException(nameof(cacheBudget));
        _cacheBudget=cacheBudget; _job=job; _cancel=cancel; _simulation=EngineFixture.Load(directory,prefix);
        using var definition=JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"world.json")));
        bool customMap=definition.RootElement.TryGetProperty("customMap",out _);
        var validator=new NativePrefixValidator(prefix.Samples,customMap);
        void Match(SimulationSample actual)
        {
            var parent = _simulation.Player.transform.parent?.position ?? default;
            validator.Match(actual,-50f*UnityEngine.Time.fixedDeltaTime*_simulation.Player.gravity,
                _simulation.Physics.PlayerTouch.Ceiling || _simulation.Player.onGround,
                new MotionVector(parent.x, parent.y), _simulation.StudioInterpolation);
        }
        var initial = EngineFixture.Sample(_simulation,0,0,"start",prefix.CaptureOrbs,prefix.CaptureMovers,prefix.CaptureSprings,prefix.CaptureUpgrades,prefix.CaptureAllUpgradeBoxes);
        try { Match(initial); }
        catch (InvalidDataException error) when (prefix.StartFrame > 0 && prefix.Inputs.Count == 0)
        {
            string field = prefix.Samples[0].Fields.FirstOrDefault(p => !initial.Fields.TryGetValue(p.Key, out string value) ||
                !CustomMapPhysics.Matches(p.Key, p.Value, value, customMap)).Key;
            throw new InvalidDataException($"Could not import the paused snapshot at frame {prefix.StartFrame} ({field ?? "sample structure"}).", error);
        }
        int frame=0;
        _simulation.StudioSample=(pu,phase) => { if(phase=="frame-end") Match(EngineFixture.Sample(_simulation,frame,pu,phase,prefix.CaptureOrbs,prefix.CaptureMovers,prefix.CaptureSprings,prefix.CaptureUpgrades,prefix.CaptureAllUpgradeBoxes)); };
        try
        {
            for(;frame<prefix.Inputs.Count;frame++)
            {
                if((frame&127)==0 && cancel()) throw new OperationCanceledException("Search cancelled while reconstructing the native prefix.");
                if(prefix.PreparedNextFrames.Count!=0)_simulation.ConfigureStudioEndPacing(prefix.PreparedNextFrames[frame]);
                _simulation.StepStudioFrame(EngineFixture.Input(prefix.Inputs[frame],frame==0 ? prefix.Previous : prefix.Inputs[frame-1]));
            }
        }
        finally { _simulation.StudioSample=null; }
        validator.Complete();
        _simulation.ConfigureStudioEndPacing(prefix.AdvanceMode=="continuous");
        NativePhysicsResiduals=validator.PhysicsResiduals;
        RenderRoundingSamples=validator.RenderRoundingSamples;
        RecoveredContactSamples=validator.RecoveredContactSamples;
        AdditionalVelocityResiduals=validator.AdditionalVelocityResiduals;
        using(var world=JsonDocument.Parse(File.ReadAllText(Path.Combine(directory,"world.json")))) _simulation.ConfigureStudioSearchGuards(world.RootElement,prefix.CaptureSprings,prefix.CaptureUpgrades);
        _simulation.StudioAfterMovement=ObserveResources;
        if (_job.Options.ForbiddenZones.Length != 0)
            _simulation.StudioSample = (_, phase) => { if (_observing && phase == "after-pu") ObserveForbiddenZones(); };
        if ((_job.Options.DisabledUpgrades & (SearchUpgrades.Zippers | SearchUpgrades.RefillOrbs)) != 0)
            _simulation.Physics.StudioMessage = ObserveUpgradeContact;
        if (_job.CourseObjectId != 0)
            _simulation.BindStudioCourse(_job.CourseObjectId, Array.Find(_job.Options.Checkpoints, p => p.Gate != null)?.Gate.Course);
        _root=_simulation.CaptureStudioState();
        _rootPrevious=prefix.Inputs.Count==0 ? prefix.Previous : prefix.Inputs.Last();
        _rootBranch=new Branch {Owner=this,Snapshot=_root};
        _resources=Resources(); ReadState(_rootPrevious);
    }
    private AbilityResources Resources() => SearchAbilityState.Resources(_simulation.Player,
        !(bool)_dead.GetValue(_simulation.Player), _job.Options.DisabledUpgrades);
    private void ObserveResources()
    {
        if(!_observing) return;
        var now=Resources();
        _policyFailure ??= now.DisabledUse(_resources, _job.Options);
        _resources=now;
    }
    private MotionVector WorldPosition()
    {
        var body = _simulation.Physics.PlayerBody();
        var origin = _simulation.WorldOriginInScene;
        return new MotionVector(body.px - origin.x, body.py - origin.y);
    }

    private void ObserveForbiddenZones()
    {
        var position = WorldPosition();
        _policyFailure ??= ForbiddenZone.BlockedBy(_job.Options.ForbiddenZones, _zonePosition, position);
        _zonePosition = position;
    }

    private void ObserveUpgradeContact(MonoBehaviour target, int message, object argument, bool after)
    {
        if (!_observing) return;
        var disabled = _job.Options.DisabledUpgrades;
        var player = _simulation.Player;
        // PhysicsWorld dispatches collision enter as 3 (trigger enter/stay/exit precede it).
        if (!after && message == 3 && (disabled & SearchUpgrades.Zippers) != 0 &&
            target is PlatformMover mover && argument is Collision2D collision &&
            collision.gameObject == player.gameObject && SearchAbilityState.IsZipper(mover))
            _policyFailure ??= "Zippers are disabled for this search.";
        if ((disabled & SearchUpgrades.RefillOrbs) == 0 || !(target is JiggleDropScript) ||
            !(argument is Collider2D other) || other.gameObject != player.gameObject) return;

        if (!after)
        {
            _beforeOrbDashes = player.airDashesLeft; _beforeOrbJumps = player.airJumpsLeft;
        }
        else if (player.airDashesLeft > _beforeOrbDashes || player.airJumpsLeft > _beforeOrbJumps)
            _policyFailure ??= "Refill orbs are disabled for this search.";
    }
    public bool TryBox(float goalX, out BoxOpportunity box)
    {
        var face = _simulation.Physics.NearbyBox(goalX + _simulation.WorldOriginInScene.x, out var data);
        box = new BoxOpportunity(face, data.Direction, data.Gap, data.Height, data.PushSpeed, data.LaunchSpeed);
        return face >= 0;
    }
    public float BoxLandingX(int index) => _simulation.Physics.BoxLandingX(index) - _simulation.WorldOriginInScene.x;

    private void ReadState(FrameInput previous)
    {
        var p=_simulation.Player; var body=_simulation.Physics.PlayerBody(); var origin=_simulation.WorldOriginInScene;
        // Working state is owned by this simulator. Archive nodes explicitly
        // Copy() it, retaining their detached motion and immutable history.
        if(State==null)State=new SearchState();
        State.MenuOpen = _job.Options.TryPauslifts && p.pauseMenu.menuOpen;
        if (_job.CourseObjectId != 0)
            State.Course = _simulation.StudioCourseFinished ? CourseSignal.Finished :
                _simulation.StudioCourseTracking ? CourseSignal.Tracking : CourseSignal.Inactive;
        State.Previous=previous;State.Phase=_simulation.StudioPhase;State.Time=_simulation.StudioNativeTime;State.Pus=_simulation.StudioPus;
        State.Scale=UnityEngine.Time.timeScale;State.BackendState=_history;State.WallJumps=p.wallJumpsLeft;
        State.BoxKey=_simulation.Physics.StudioBoxKey();
        State.HorizontalTarget=HorizontalTarget();
        var motion=State.Player;
        motion.Position=new MotionVector(body.px-origin.x,body.py-origin.y);motion.Velocity=new MotionVector(body.vx,body.vy);
        motion.Momentum=new MotionVector(p.momentum.x,p.momentum.y);motion.Grounded=p.onGround;motion.Dashing=p.dashActive;
        motion.ControlVelocity=new MotionVector(p.Velocity.x,p.Velocity.y);motion.PlatformVelocity=new MotionVector(p.movingPlatformVelocity.x,p.movingPlatformVelocity.y);
        motion.FramesSinceDash=p.framesSinceLastDash;
        motion.OnWall=p.OnWall;motion.FacingRight=p.facingRight;motion.Cutscene=(int)p.cutsceneMode;
        motion.JumpBuffered=(bool)JumpBuffer.GetValue(p);motion.JumpCutBuffered=(bool)JumpCut.GetValue(p);motion.DashBuffered=(bool)DashBuffer.GetValue(p);
        motion.RecentlyJumped=(bool)RecentJump.GetValue(p);motion.WallCoyoteFrames=(float)WallCoyote.GetValue(p);
        motion.DashFramesRemaining=(float)DashFrames.GetValue(p);motion.DashCooldown=p.dashCooldown;
        motion.WallJumpLock=p.wallJumpMovementLockRemaining;motion.WallJumpDirection=p.wallJumpDirection;
        motion.AirDashes=p.airDashesLeft;motion.AirJumps=p.airJumpsLeft;motion.Dead=!Resources().Alive;
        motion.PhysicsSimulated=p.GetComponent<UnityEngine.Rigidbody2D>().simulated;
        motion.NormalJump=(bool)NormalJump.GetValue(p);motion.DashBounceFrames=(int)DashBounce.GetValue(p);
        var direction=(UnityEngine.Vector2)DashDirection.GetValue(p);motion.DashDirection=new MotionVector(direction.x,direction.y);
        motion.OnMovingPlatform=p.currentlyTouchedMovingPlatform!=null || (float)PlatformCoyote.GetValue(p)>0;
        motion.FinalWallCling=(bool)FinalCling.GetValue(p);
    }
    public void Restore(SearchState snapshot)
    {
        CheckThread();
        if(snapshot.BackendState!=null && !(snapshot.BackendState is History)) throw new InvalidOperationException("Invalid game-code search history.");
        var target=(History)snapshot.BackendState;
        if(target!=null && target.Owner!=_job.Id) throw new InvalidOperationException("Search histories belong to their creating job.");
        var path=new Stack<History>(); var cursor=target;
        while(cursor!=null && !_cache.ContainsKey(cursor)) { path.Push(cursor); cursor=cursor.Parent; }
        var branch=cursor==null ? _rootBranch : _cache[cursor];
        RestoreBranch(branch);
        FrameInput previous=cursor?.Input ?? _rootPrevious;
        if(path.Count>0) _cacheReplays++;
        while(path.Count>0)
        {
            if((_replayFrames&63)==0 && _cancel()) throw new OperationCanceledException("Search cancelled during branch reconstruction.");
            var node=path.Pop(); long before=_simulation.StudioPus;
            _simulation.StepStudioFrame(EngineFixture.Input(node.Input,previous)); previous=node.Input; _history=node;
            _replayPus+=_simulation.StudioPus-before;
            _replayFrames++;
            Remember(node);
        }
        _historyValid=true; _resources=Resources(); ReadState(previous);
    }
    private void Remember(History node)
    {
        if(_branchMode || node.Depth%32!=0 || _cache.ContainsKey(node)) return;
        CaptureCurrent();
    }
    private void CheckThread()
    { if(Thread.CurrentThread.ManagedThreadId!=_ownerThread) throw new InvalidOperationException("Search snapshots must stay on their owning worker thread."); }
    private void Touch(Branch branch)
    { if(branch.Link!=null){_lru.Remove(branch.Link);_lru.AddLast(branch.Link);} }
    private Branch CaptureCurrent()
    {
        if(_history==null) return _rootBranch;
        if(_cache.TryGetValue(_history,out var existing)){Touch(existing);return existing;}
        long before=GC.GetAllocatedBytesForCurrentThread()-_simulation.SharedBytes;
        var snapshot=_simulation.CaptureStudioState();
        long bytes=Math.Max(4096,GC.GetAllocatedBytesForCurrentThread()-_simulation.SharedBytes-before);
        var branch=new Branch {Owner=this,History=_history,Snapshot=snapshot,Bytes=bytes};
        // Retained snapshots have an allocation-based byte budget. A single
        // oversized temporary parent token is usable without entering the cache.
        if(bytes<=_cacheBudget)
        {
            while(_cacheBytes+bytes>_cacheBudget && _lru.First!=null)
            {var old=_lru.First.Value;_lru.RemoveFirst();old.Link=null;_cache.Remove(old.History);_cacheBytes-=old.Bytes;}
            branch.Link=_lru.AddLast(branch);_cache.Add(_history,branch);_cacheBytes+=bytes;
        }
        return branch;
    }
    public object CaptureBranch()
    {
        CheckThread(); _branchMode=true;
        if(!_historyValid) throw new InvalidOperationException("Restore a valid search state before capturing a branch.");
        return CaptureCurrent();
    }
    public void RestoreBranch(object token)
    {
        CheckThread();
        if(!(token is Branch branch) || !ReferenceEquals(branch.Owner,this)) throw new InvalidOperationException("Branch snapshots belong to their creating simulator.");
        _historyValid=false;
        _simulation.RestoreStudioState(branch.Snapshot);_history=branch.History;_historyValid=true;Touch(branch);_cacheHits++;
        _resources=Resources();ReadState(_history?.Input ?? _rootPrevious);
    }
    public bool Step(FrameInput input,SearchAbilities abilities,out string unsupported)
    {
        CheckThread();
        if (!StepNative(input,State.Previous,abilities,out unsupported)) return false;
        _history=new History(_history,input,_job.Id); _historyValid=true;ReadState(input); Remember(_history); return true;
    }
    private sealed class PreviewBranch
    {
        internal EngineSearchSimulation Owner;
        internal StudioSnapshot Snapshot;
        internal FrameInput Previous;
    }
    // Preview never enters the search history/cache or its ability policy.
    // Resets, menus and death/respawn frames are real recorded inputs too.
    internal object CapturePreview()
    {
        CheckThread();
        return new PreviewBranch { Owner=this, Snapshot=_simulation.CaptureStudioState(), Previous=State.Previous };
    }
    internal void RestorePreview(object token)
    {
        CheckThread();
        if (!(token is PreviewBranch branch) || !ReferenceEquals(branch.Owner,this)) throw new InvalidOperationException("Preview snapshots belong to their creating simulator.");
        _simulation.RestoreStudioState(branch.Snapshot); _historyValid=false; _observing=false;
        ReadState(branch.Previous);
    }
    internal bool StepPreview(FrameInput input, out string unsupported)
    {
        CheckThread(); unsupported=null; _historyValid=false; _observing=false;
        try { _simulation.ConfigureStudioEndPacing(false); _simulation.StepStudioFrame(EngineFixture.Input(input,State.Previous)); ReadState(input); return true; }
        catch (NotSupportedException error) { unsupported=error.Message; return false; }
    }
    internal bool StepNative(FrameInput input,FrameInput previous,SearchAbilities abilities,out string unsupported)
    {
        unsupported=null;
        if(abilities!=_job.Options.Abilities) throw new InvalidOperationException("A worker's ability policy cannot change during a job.");
        if(!Resources().Alive) return false;
        var actions=input.Held|input.Press;
        bool menu = input.Pressed(Buttons.Menu,previous);
        if ((actions & Buttons.Menu) != 0 && (!_job.Options.TryPauslifts || VmanScript.isCurrentlyVman ||
            (menu && !_simulation.Player.pauseMenu.menuOpen && (!_simulation.Player.dashActive || UnityEngine.Time.timeScale <= 0))))
        { unsupported="A pauslift needs a live dash after freeze, outside VMAN."; return false; }
        if((actions&Buttons.Reset)!=0 || ((abilities&SearchAbilities.Jump)==0 && (actions&(Buttons.Jump|Buttons.Jump2))!=0) ||
            ((abilities&SearchAbilities.Dash)==0 && (actions&(Buttons.Dash|Buttons.Dash2))!=0))
        { unsupported="Input is outside this search's allowed actions."; return false; }
        try
        {
            _historyValid=false;
            _resources=Resources(); _policyFailure=null; _observing=true;
            bool restricted = _job.Options.ForbiddenZones.Length != 0;
            if (restricted)
            {
                _zonePosition = WorldPosition();
                unsupported = ForbiddenZone.BlockedBy(_job.Options.ForbiddenZones, _zonePosition, _zonePosition);
                if (unsupported != null) return false;
            }
            bool wasOpen = menu && _simulation.Player.pauseMenu.menuOpen;
            _simulation.StepStudioFrame(EngineFixture.Input(input,previous)); ObserveResources();
            if (menu && wasOpen == _simulation.Player.pauseMenu.menuOpen)
            { unsupported="The in-game menu did not toggle."; return false; }
            if (restricted) ObserveForbiddenZones();
            if(_policyFailure!=null) { unsupported=_policyFailure; return false; }
            if(!Resources().Alive) return false;
            return true;
        }
        catch(NotSupportedException error) { unsupported=error.Message; return false; }
        finally { _observing=false; }
    }
}
