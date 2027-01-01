using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using IGTAP.EngineSim;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

// Runs the pinned upstream OfflineSolver itself. FrameSearch is its narrow
// execution adapter; archive selection, mutations, plateau walking, splicing,
// input compression and worker caches remain upstream code.
internal static class WaveSearch
{
    public static SearchResult Run(SearchJob job, Func<bool> cancel, Action<SearchResult> progress, Func<SearchJob, ISearchSimulation> factory)
    {
        if (job.Simulator != EngineSearchSpec.Backend) throw new NotSupportedException("Wave search requires the prepared game-code host.");
        var watch = Stopwatch.StartNew();
        var options = job.Options;
        var route=new CheckpointRoute(options);var last=route[route.Count-1];
        var guide = job.Guide ?? GeometryGuide.Create(job, route);
        var budget = AdaptiveFrameBudget.Create(job, route, guide);
        var forced=options.Checkpoints.Length==0?null:new OfflineSolver.ForcedPath();
        if (forced != null) foreach (var checkpoint in options.Checkpoints)
        {
            float rx = checkpoint.Gate?.HalfWidth ?? checkpoint.Radius, ry = checkpoint.Gate?.HalfHeight ?? checkpoint.Radius;
            forced.Via.Add(new OfflineSolver.Box(new WorldPos(checkpoint.X-rx, checkpoint.Y-ry), new WorldPos(checkpoint.X+rx, checkpoint.Y+ry)));
        }
        long pus = 0, unsupported = 0,lookaheadFrames=0;
        long boxFrames = 0;
        int boxSeedsClaimed = 0;
        bool Stop() => cancel() || (job.WallclipTime?.Expired() ?? watch.Elapsed.TotalSeconds >= options.Seconds);
        bool Allowed(InputTick i) => float.IsFinite(i.x) && float.IsFinite(i.y) && Math.Abs(i.x) <= 1 && Math.Abs(i.y) <= 1 &&
            (!i.held || (options.Abilities & SearchAbilities.Jump) != 0) && (!i.dash || (options.Abilities & SearchAbilities.Dash) != 0) &&
            (!i.studioMenu || options.TryPauslifts) && !i.reset && i.pause == 0 && i.pauseTick == 0 && i.pauseFrame == 0 && i.dashJump == 0 && i.springDash == 0 &&
            !i.lockX.HasValue && !i.lockY.HasValue && !i.turnX.HasValue && !i.turnY.HasValue;
        InputTick Tick(FrameInput i) => new InputTick { x = i.X, y = i.Y, held = i.Down(Buttons.Jump),
            dash = i.Down(Buttons.Dash), studioMenu = i.Down(Buttons.Menu) };
        var seeds = new List<List<InputTick>>();
        void AddSeed(FrameInput[] seed)
        {
            if (seed.Length == 0 || seed.Any(i => (i.Held & ~(Buttons.Jump | Buttons.Dash | Buttons.Menu)) != 0)) return;
            var ticks = seed.Select(Tick).ToList();
            if (ticks.All(Allowed)) seeds.Add(ticks);
        }
        AddSeed(job.SeedInputs.Take(budget?.Limit ?? options.FrameLimit).ToArray());
        if (job.CrossingSeeds != null)
            foreach (var shortcut in job.CrossingSeeds) AddSeed(shortcut);
        string caps = "NONE";
        if (job.WallJumpUnlocked && (options.Abilities & SearchAbilities.WallJump) != 0) caps = "WJ";
        if ((options.Abilities & SearchAbilities.Dash) != 0) caps = (caps == "NONE" ? "" : caps + "_") + "DS";
        OfflineSolver solver=null;
        solver = new OfflineSolver(() =>
        {
            var adapter = (EngineSearchSimulation)factory(job); var sim = adapter.Native;
            if (budget != null)
            {
                sim.StudioFrameLimit = () => budget.Limit;
                sim.StudioDiversify = () => budget.Stalled;
            }
            // Generate once, using this worker's own start snapshot. Wave
            // evaluates the resulting ordinary inputs and can mutate them.
            if (sim.Physics.StudioBoxBodies.Length != 0 && adapter.State.Player.Grounded &&
                (options.Abilities & SearchAbilities.Jump) != 0 &&
                Interlocked.CompareExchange(ref boxSeedsClaimed, 1, 0) == 0)
            {
                var target = route.Next(route.AdvanceState(0, adapter.State));
                if (adapter.TryBox(target.X, out var box))
                {
                    var root = adapter.CaptureBranch();
                    sim.StudioBoxSeeds = new List<List<InputTick>>();
                    int patterns = box.Patterns(adapter.State, options.Abilities);
                    for (int i = 0; i < patterns && !Stop(); i++)
                    {
                        var plan = new BoxApproach(adapter, box, adapter.State.Pus, i);
                        var rows = new List<InputTick>();
                        int before = sim.StudioPus;
                        for (int frame = 0; frame < Math.Min(budget?.Limit ?? options.FrameLimit, job.Fps * 2) && !Stop(); frame++)
                        {
                            var input = plan.Input(adapter.State, target.X);
                            if (!adapter.Step(input, options.Abilities, out _)) break;
                            rows.Add(new InputTick { x = input.X, held = input.Down(Buttons.Jump), dash = input.Down(Buttons.Dash) });
                        }
                        Interlocked.Add(ref boxFrames, rows.Count);
                        Interlocked.Add(ref pus, sim.StudioPus - before);
                        if (rows.Count > 0) sim.StudioBoxSeeds.Add(rows);
                        adapter.RestoreBranch(root);
                    }
                }
            }
            FrameInput lastFrame=job.Start.Previous;
            string blockedBy = null;
            if(forced!=null)sim.ConfigureStudioCheckpoints(Array.ConvertAll(options.Checkpoints,p=>
                new[]{p.X,p.Y,p.Radius,p.Gate == null ? 0f : p.Gate.Finish ? 2f : 1f}));
            sim.ConfigureStudioOfflineSearch(input =>
            {
                int before = sim.StudioPus;
                var frame = new FrameInput { X = input.X, Y = input.Y, Held = (Buttons)input.Held,
                    ExactEdges = true, Press = (Buttons)input.Press, Release = (Buttons)input.Release };
                bool ok = adapter.StepNative(frame, default, options.Abilities, out var reason);
                blockedBy = reason;
                lastFrame=frame;
                Interlocked.Add(ref pus, sim.StudioPus - before);
                if (!ok && reason != null) Interlocked.Increment(ref unsupported);
                return ok;
            }, ()=>Stop() || solver.StudioStopped, options.FrameLimit, last.X, last.Y,last.Radius,job.Objective?.HasRanking==true?Rank:null);
            bool launches = MomentumPolicy.CanTryLaunch(options);
            Func<bool> stopTechniques = Stop;
            if (options.TryWallclips || options.TryPauslifts || launches)
                sim.ConfigureStudioTechniques(remaining => {
                    var boosts = launches ? adapter.MomentumInputs(remaining, route.Next(sim.StudioCheckpoint),
                        remaining == options.FrameLimit, stopTechniques) : Array.Empty<FrameInput[]>();
                    var lifts = options.TryPauslifts ? adapter.PausliftInputs(remaining, stopTechniques) : Array.Empty<FrameInput[]>();
                    var clips = options.TryWallclips ? adapter.WallclipInputs(remaining) : Array.Empty<FrameInput[]>();
                    if (boosts.Length + lifts.Length + clips.Length == 0) return Array.Empty<List<InputTick>>();
                    return lifts.Concat(clips).Concat(boosts).Select(rows => rows.Select(Tick).ToList()).ToArray();
                });
            double Carry(MotionVector point, SearchCheckpoint target)
            {
                var b = sim.Physics.PlayerBody(); var m = sim.Player.momentum;
                return MomentumPolicy.Credit(point, new MotionVector(b.vx,b.vy), new MotionVector(m.x,m.y), target, adapter.HorizontalTarget());
            }
            if (guide != null || options.MaintainMomentum)
                sim.StudioGuideDistance = progress => {
                    var position = sim.PlayerWorld;
                    var point = new MotionVector(position.x, position.y);
                    double direct = route.DistanceToNext(progress, point);
                    double credit = options.MaintainMomentum && progress < route.Count ? Carry(point, route.Next(progress)) : 0;
                    return (float)(direct + (guide?.ExtraDistance(point, progress, direct) ?? 0) - credit);
                };
            if (job.Routes != null || budget != null)
                sim.StudioSearchTrail = (inputs, length, progress, position, time, finished) => {
                    job.WallclipTime?.Reached(progress);
                    var point = new MotionVector(position.x, position.y);
                    double distance = route.DistanceToNext(progress, point);
                    if (!finished && blockedBy == null) budget?.Observe(length, progress, distance);
                    if (job.Routes == null) return;
                    double rank = finished ? time * job.Fps : length;
                    if (!job.Routes.MayKeep(progress, distance, length, rank)) return;
                    var p = sim.Player;
                    int motion = (p.facingRight ? 1 : 0) | (p.onGround ? 2 : 0) | (p.OnWall ? 4 : 0) | (p.dashActive ? 8 : 0)
                        | (p.airDashesLeft << 4) | (p.airJumpsLeft << 8) | ((p.wallJumpsLeft + 1) << 12);
                    var key = new SearchRoutes.ArrivalKey(point, new MotionVector(p.Velocity.x, p.Velocity.y), motion, sim.StudioPhase, sim.Physics.StudioBoxKey());
                    job.Routes.Offer(progress, distance, length, rank, key,
                        () => Frames(inputs, job.Start.Previous, length), blockedBy: finished ? null : blockedBy);
                };
            float Rank(int arrival)
            {
                MotionVector Position(){var body=sim.Physics.PlayerBody();var shift=sim.WorldOriginInScene;return new MotionVector(body.px-shift.x,body.py-shift.y);}
                var b=sim.Physics.PlayerBody(); var m=sim.Player.momentum;
                double bonus=job.Objective.CarryTieBreak(Position(),new MotionVector(b.vx,b.vy),new MotionVector(m.x,m.y),adapter.HorizontalTarget());
                if (!job.Objective.HasLookahead) return (float)((arrival-bonus)/job.Fps);
                var snapshot=sim.CaptureStudioState();var previous=lastFrame;
                void Restore(){sim.RestoreStudioState(snapshot);previous=lastFrame;}
                bool Advance(FrameInput input){bool ok=adapter.StepNative(input,previous,options.Abilities,out _);previous=input;return ok;}
                var price=job.Objective.Evaluate(arrival,Position(),lastFrame,Position,()=>sim.StudioPus,Advance,Restore,bonus);
                Interlocked.Add(ref lookaheadFrames,price.Frames);Interlocked.Add(ref pus,price.Pus);Interlocked.Add(ref unsupported,price.Unsupported);
                return (float)(price.Score/job.Fps);
            }
            return sim;
        }, caps, seeds, path:forced,guide: guide == null && !options.MaintainMomentum ? 0 : 1, rng: options.Seed) { NoResets = true,
            StateBudget = 64L * 1024 * 1024, ArchiveBudget = 64L * 1024 * 1024,
            Accept = inputs => inputs.Count <= options.FrameLimit && inputs.All(Allowed) };
        var result = new SearchResult { JobId = job.Id, MovieHash = job.MovieHash, Simulator = job.Simulator, Algorithm = "wave",
            Status = "Wave search", Message = "Upstream archive/mutation/splice solver, adapted to movie frames. Native verification required." };
        void Publish(bool done)
        {
            List<InputTick> best;
            lock (solver.Shared){best = solver.Shared.Inputs?.ToList();result.BestScore=best==null?double.MaxValue:job.Objective?.HasRanking==true?solver.Shared.Time*job.Fps:best.Count;}
            result.Inputs = best == null ? Array.Empty<FrameInput>() : Frames(best, job.Start.Previous);
            result.BestFrames = best?.Count ?? -1; result.Depth = result.BestFrames < 0 ? 0 : result.BestFrames;
            if (best != null) budget?.Found(best.Count);
            budget?.Report(result);
            result.Evaluated = Interlocked.Read(ref solver.Runs); result.SimulatedFrames = Interlocked.Read(ref solver.Ticks)+Interlocked.Read(ref lookaheadFrames)+Interlocked.Read(ref boxFrames);
            result.LookaheadSimulatedFrames=Interlocked.Read(ref lookaheadFrames);
            result.Pus = Interlocked.Read(ref pus); result.Unsupported = Interlocked.Read(ref unsupported); result.Reached = Interlocked.Read(ref solver.Finishes);
            result.ArchiveCells = solver.StudioArchiveCells; result.Splices = Interlocked.Read(ref solver.Splices);
            result.PlateauDrifts = Interlocked.Read(ref solver.Drifts); result.StateHits = Interlocked.Read(ref solver.StateHits); result.StateReplays = Interlocked.Read(ref solver.StateReplays);
            result.WaveTiesBehind = Interlocked.Read(ref solver.Behind);
            result.WaveShifts = Interlocked.Read(ref solver.StudioShifts);
            result.WallclipTrials = Interlocked.Read(ref solver.StudioWallclipTrials);
            result.PausliftTrials = Interlocked.Read(ref job.PausliftTrials);
            result.WallclipExtraSeconds = job.WallclipTime?.AddedSeconds ?? 0;
            result.CheckpointCount=route.Count;result.CheckpointsReached=forced==null?(result.Inputs.Length>0?1:0):solver.MostWaypoints;
            result.Seconds = watch.Elapsed.TotalSeconds; result.Finished = done; progress?.Invoke(result.Copy());
        }
        var threads = solver.Start(options.Workers);
        try
        {
            while (threads.Any(t => t.IsAlive))
            {
                if (Stop()) solver.Stop();
                Publish(false);
                foreach (var thread in threads) thread.Join(50);
            }
            if (solver.StudioErrors.TryDequeue(out var error))
            { if(error is OperationCanceledException)throw error; throw new InvalidOperationException("Wave search worker failed: " + error.Message, error); }
            Publish(true);
            result.Status = cancel() ? "Cancelled" : result.Inputs.Length > 0 ? "Wave candidate found" : "Budget reached";
            result.Message = "Upstream exploration, mutations, plateau walking and splicing. Macro-tick technique offsets are excluded; input rows use this TAS's FPS. Best found, not a global optimum. Native verification required.";
            if (!cancel() && result.Inputs.Length > 0)
            {
                var sim = new RouteSearchSimulation(factory(job),route);var root=job.Start.Copy();root.Checkpoint=route.AdvanceState(0,sim.State);sim.Restore(root); var path = new List<MotionVector> { sim.State.Player.Position };
                foreach (var input in result.Inputs)
                { if (!sim.Step(input, options.Abilities, out var reason)) throw new InvalidOperationException("Wave search result failed its frame replay: " + reason); path.Add(sim.State.Player.Position); }
                result.Path = path.ToArray();result.NearestDistance=route.Remaining(sim.State);result.CheckpointsReached=sim.State.Checkpoint;
                if (!route.Finished(sim.State)) throw new InvalidOperationException("Wave search result did not visit all checkpoints in order and finish at the last point.");
            }
            return result;
        }
        finally { solver.Stop(); foreach (var thread in threads) thread.Join(); }
    }
    private static FrameInput[] Frames(IReadOnlyList<InputTick> ticks, FrameInput previous, int length = -1)
    {
        var result = new FrameInput[length < 0 ? ticks.Count : length];
        for (int i = 0; i < result.Length; i++)
        {
            var input = Simulation.StudioSearchInput(ticks[i], new StudioInput { Held = (int)previous.Held });
            result[i] = new FrameInput { X = input.X, Y = input.Y, Held = (Buttons)input.Held }; previous = result[i];
        }
        return result;
    }
}
