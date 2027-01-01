using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal static class BeamSearchTests
{
    private sealed class BoxTarget : ISearchSimulation, IBoxSearchSimulation
    {
        public SearchState State { get; private set; } = new SearchState();
        public int Reads;
        public void Restore(SearchState state) => State = state.Copy();
        public bool TryBox(float goalX, out BoxOpportunity box)
        {
            Reads++;
            box = new BoxOpportunity(0, Math.Sign(goalX), 52.5f, 64, 210, 0);
            return true;
        }
        public float BoxLandingX(int index) => -100;
        public bool Step(FrameInput input, SearchAbilities abilities, out string reason)
        {
            reason = null;
            State.Previous = input;
            State.Pus++;
            State.Player.Position = new MotionVector(-10, 0);
            return true;
        }
    }

    private sealed class Counts
    {
        internal long Steps, Captures, Restores;
        internal readonly ConcurrentDictionary<int, int> Owners = new ConcurrentDictionary<int, int>();
    }
    private sealed class Sim : IBranchSearchSimulation
    {
        private readonly SearchJob _job;
        private readonly Counts _counts;
        private readonly int _thread = Thread.CurrentThread.ManagedThreadId, _kind;
        private int _frame, _stage;
        private readonly struct Mark
        {
            internal readonly int Frame, Stage;
            internal Mark(int frame, int stage) { Frame = frame; Stage = stage; }
        }
        private sealed class Branch { internal Sim Owner; internal SearchState State; }
        public SearchState State { get; private set; }
        public SearchCacheStatistics CacheStatistics => new SearchCacheStatistics(_counts.Restores, 0, 0, 0);
        internal Sim(SearchJob job, Counts counts, int kind)
        { _job = job; _counts = counts; _kind = kind; _counts.Owners.TryAdd(_thread, 1); Restore(job.Start); }
        private void CheckThread()
        { if (Thread.CurrentThread.ManagedThreadId != _thread) throw new Exception("A simulator moved between worker threads."); }
        public void Restore(SearchState state)
        {
            CheckThread(); State = state.Copy();
            var mark = state.BackendState is Mark saved ? saved : default; _frame = mark.Frame; _stage = mark.Stage;
        }
        public object CaptureBranch()
        { CheckThread(); Interlocked.Increment(ref _counts.Captures); return new Branch { Owner = this, State = State.Copy() }; }
        public void RestoreBranch(object token)
        {
            CheckThread(); var branch = (Branch)token;
            if (!ReferenceEquals(branch.Owner, this)) throw new Exception("A branch crossed simulator ownership.");
            Interlocked.Increment(ref _counts.Restores); Restore(branch.State);
        }
        public bool Step(FrameInput input, SearchAbilities abilities, out string reason)
        {
            CheckThread(); Interlocked.Increment(ref _counts.Steps); reason = null;
            if (_kind == 4) { reason = "Blocked test rollout"; return false; }
            _frame++; var p = State.Player;
            if (_kind == 0)
            {
                float x = Math.Max(-3, Math.Min(5, p.Position.X + input.X)), y = Math.Max(0, Math.Min(4, p.Position.Y + input.Y));
                if (p.Position.X <= 0 && x > 0 && y < 3) x = 0;
                p.Position = new MotionVector(x, y);
            }
            else if (_kind == 1 || _kind == 2)
            {
                bool press = input.Pressed(Buttons.Jump, State.Previous), release = input.Released(Buttons.Jump, State.Previous);
                if (press && _frame != 3 || _frame == 3 && (!press || _kind == 2 && !release)) return false;
                if (_frame == 3) _stage = 1;
                p.JumpBuffered = _stage == 1;
                if (_frame >= 8 && _stage == 1) p.Position = new MotionVector(10, 0);
            }
            else p.Position = new MotionVector(p.Position.X + input.X * (input.Y < 0 ? 2 : 1), 0);
            State.Previous = input; State.WallJumps = _stage;
            State.Time = (double)_frame / _job.Fps; State.Pus = _frame * 50 / _job.Fps; State.Phase = State.Time % .02;
            State.BackendState = new Mark(_frame, _stage); return true;
        }
    }
    private sealed class DelayedScreen : IBeamGpuScreen
    {
        private readonly Counts _counts;
        public int Active, Batches, Overlap;
        public string Status => "GPU Search test";
        public DelayedScreen(Counts counts) { _counts = counts; }
        public System.Collections.Generic.IReadOnlyList<BeamGpuProposal> Screen(SearchJob job,
            System.Collections.Generic.IReadOnlyList<BeamGpuAnchor> starts, int seed, out int rollouts)
        {
            if (Interlocked.Increment(ref Active) != 1) throw new Exception("Concurrent access to one GPU queue.");
            try
            {
                if (Interlocked.Increment(ref Batches) == 1)
                {
                    long before = Interlocked.Read(ref _counts.Steps);
                    if (SpinWait.SpinUntil(() => Interlocked.Read(ref _counts.Steps) > before, 600)) Overlap++;
                }
                rollouts = job.Options.GpuBatchSize * 3;
                return new[] { new BeamGpuProposal(starts.Count - 1, new[] { new FrameInput { X = 1 } }) };
            }
            finally { Interlocked.Decrement(ref Active); }
        }
    }

    private static SearchJob Job(int horizon = 20) => new SearchJob { Fps = 280, HalfWidth = 1, HalfHeight = 1,
        Start = new SearchState { Player = new PlayerMotion() }, Options = new SearchOptions {
            GoalSet = true, GoalX = 4, GoalY = 0, GoalRadius = 1, Horizon = horizon, Workers = 2, Seconds = 2,
            Abilities = SearchAbilities.None, BeamWidth = 8, ChunkFrames = 6 } };
    private static void CheckMomentum(Action<bool,string> Check)
    {
        var carry = Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>("{}");
        Check(carry.MaintainMomentum && MomentumPolicy.CanTryBounces(carry), "Older jobs should enable momentum by default.");
        carry.MaintainMomentum = false;
        Check(!carry.Copy().MaintainMomentum && !MomentumPolicy.CanTryBounces(carry) &&
            !Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(carry)).MaintainMomentum,
            "An explicit opt-out must survive worker export and copies.");
        carry.MaintainMomentum = true;
        carry.DisabledUpgrades = SearchUpgrades.OmniDash;
        Check(!MomentumPolicy.CanTryBounces(carry), "Omni dash restriction must suppress bounce trials.");
        var tuning = new MovementParameters { RunSpeed=46, DashSpeed=167, MomentumDecay=1.11f, FlatMomentumDecay=4 };
        float Speed(bool dash, bool omni) => MomentumPolicy.HorizontalTarget(carry, tuning, dash, omni);
        Check(MomentumPolicy.CanTryLaunch(carry) && Math.Abs(Speed(true,true)-2546.02f)<.001f,
            "An Omni restriction must still allow ordinary forward supers.");
        carry.DisabledUpgrades = SearchUpgrades.None;
        Check(Speed(false,false)==460 && Speed(true,true)==5000 && Math.Abs(Speed(true,false)-2546.02f)<.001f,
            "Flat speed targets follow live ability unlocks.");
        carry.Abilities = SearchAbilities.Dash;
        Check(Speed(true,true)==1670 && !MomentumPolicy.CanTryLaunch(carry), "Jump disabled leaves only a dash.");
        carry.Abilities = SearchAbilities.Jump;
        Check(Speed(true,true)==460 && !MomentumPolicy.CanTryLaunch(carry), "Dash disabled leaves running.");
        var copy = new SearchState { HorizontalTarget=2546.02f }.Copy();
        Check(copy.HorizontalTarget==2546.02f && !Newtonsoft.Json.JsonConvert.SerializeObject(copy).Contains("HorizontalTarget"),
            "The live reference follows branches but is not persisted in jobs.");
        foreach (var allowed in new[] { SearchAbilities.Dash, SearchAbilities.Jump })
        { carry.Abilities = allowed; Check(!MomentumPolicy.CanTryBounces(carry), "A bounce requires both jump and dash."); }
        var target = new SearchCheckpoint { X = 1000, Radius = 10 };
        var moving = new MotionVector(2400, 0);
        var away = new MotionVector(-2400, 0);
        double Credit(MotionVector v, MotionVector m) => MomentumPolicy.Credit(default, v, m, target);
        Check(Credit(moving, moving) > Credit(moving, new MotionVector(600,0)) && Credit(moving,default) == 0,
            "Reward carried momentum over a transient velocity spike.");
        Check(Credit(default,moving)==0 && Credit(away,moving)==0 && Credit(moving,away)==0 &&
            MomentumPolicy.Credit(new MotionVector(995,0),moving,moving,target)==0, "No bonus for blocked, reversed or finished motion.");
        double SpeedCredit(MotionVector v, float speed) => MomentumPolicy.Credit(default,v,default,target,speed);
        Check(SpeedCredit(moving,2546.02f)>SpeedCredit(moving,5000) && SpeedCredit(moving,5000)>0 &&
            SpeedCredit(away,460)==0 && SpeedCredit(default,460)==0, "Useful horizontal speed is relative to available upgrades.");
        Check(SpeedCredit(new MotionVector(5100,0),5000)>SpeedCredit(new MotionVector(5000,0),5000),
            "A reference must not clip real boosts from the environment.");
        var objective = new CheckpointSearchObjective { MaintainMomentum = true, Next = target };
        var carrySim = new BoxTarget();
        carrySim.State.Player.Momentum = carrySim.State.Player.Velocity = moving;
        var ranked = objective.Evaluate(carrySim, 100, SearchAbilities.None);
        Check(ranked.Score < 100 && ranked.Score > 99 && ranked.Frames == 0, "Intermediate momentum breaks ties without changing whole-frame order or adding simulation.");
        objective.Next = null;
        Check(!objective.HasRanking && objective.Evaluate(carrySim, 100, SearchAbilities.None).Score == 100, "Final time must remain exact.");
        foreach (int side in new[] {-1,1})
        foreach (int fps in new[] {30, 144, 280})
        {
            var launch = MomentumPolicy.Super(fps, fps, side);
            Check(launch.Length<=fps && launch[0].Held==Buttons.Dash && launch[^1].Held==Buttons.Jump &&
                launch.All(row=>row.X==side && row.Y==0 && !row.ExactEdges),
                "Grounded supers need no Omni input, in either direction.");
            var trials = MomentumPolicy.Trials(fps, fps, side*2000, side*1500, 140, 1670);
            Check(trials.Length == 2 && trials[0][0].X == 0 && trials[1][0].X == side &&
                trials.All(t => t.Length <= fps && t[0].Y == -1 && t[0].Held == Buttons.Dash &&
                    t[^1].Held == Buttons.Jump && t[^1].X == side && t.All(i => !i.ExactEdges)),
                "Bidirectional momentum trials use normal button transitions at the movie FPS.");
        }
        Check(MomentumPolicy.Trials(144, 2, 2000, 1500, 175, 1670).Length == 0, "Skip incomplete bounce windows.");
    }

    public static void Run()
    {
        int checks = 0;
        void Check(bool condition, string why) { if (!condition) throw new Exception(why); checks++; }
        CheckMomentum(Check);
        var gpuJob = Job(200);
        gpuJob.Options.GoalX = 10000;
        string beforeGpu = SearchFiles.Hash(gpuJob.Options);
        gpuJob.Options.GpuBatchSize = 32768;
        Check(SearchFiles.Hash(gpuJob.Options) == beforeGpu, "Unused GPU Search settings change legacy hashes.");
        gpuJob.Options.GpuAssist = gpuJob.Options.GpuSearch = true;
        Check(gpuJob.Options.Copy().GpuSearch && gpuJob.Options.Copy().GpuBatchSize == 32768, "Stage lost GPU Search settings.");
        gpuJob.Options.GpuBatchSize = 20000;
        bool badBatch = false;
        try { gpuJob.Validate(); } catch (ArgumentException) { badBatch = true; }
        Check(badBatch, "Non-power-of-two GPU Search batch rejected before dispatch.");
        gpuJob.Options.GpuBatchSize = 16384;
        var concurrent = new Counts();
        var delayed = new DelayedScreen(concurrent);
        var screened = new SectionSearch().Run(gpuJob, () => Volatile.Read(ref delayed.Batches) >= 5,
            null, j => new Sim(j, concurrent, 3), delayed);
        Check(delayed.Overlap == 1, "CPU expansion continues during GPU dispatch.");
        Check(screened.GpuRollouts == 3L * 16384 * delayed.Batches && screened.GpuProposals > 0, "Count dispatched work and CPU checks separately.");
        Check(delayed.Active == 0 && screened.Status == "Cancelled" && screened.BestFrames < 0, "No outstanding GPU access or unverified goal after cancellation.");
        var target = new BoxTarget();
        target.TryBox(-100, out var normal);
        var approach = new BoxApproach(target, normal, 200, 3);
        var state = new SearchState { Pus = 200, BoxKey = 123 };
        state.Player.Grounded = true;
        Check(approach.Input(state, 40).X == -1 && !approach.Input(state, 40).Down(Buttons.Jump), "Walk toward the box before jumping.");
        state.Pus += 14;
        Check(approach.Input(state, 40).Down(Buttons.Jump), "Box push duration uses PUs, independent of movie FPS.");
        state.Player.Grounded = false;
        state.Pus += 6;
        Check(!approach.Input(state, 40).Down(Buttons.Jump), "Release jump in the air.");
        state.Player.Grounded = true;
        Check(approach.Input(state, 40).Down(Buttons.Jump) && approach.Input(state, 40).X == 1, "Jump toward the goal only after landing.");
        var fixedBox = new BoxOpportunity(0, 1, 52.5f, 64, 0, 0);
        const SearchAbilities both = SearchAbilities.Jump | SearchAbilities.Dash;
        state.Player.AirDashes = 1;
        Check(fixedBox.Patterns(state, both) == 3 && normal.Patterns(state, both) == 8,
            "Fixed boxes are jump targets without walk or dash proposals.");
        var slowPush = new BoxOpportunity(0, 1, 52.5f, 64, 52.5f, 0);
        var fastPush = new BoxOpportunity(0, 1, 52.5f, 64, 420, 0);
        Check(!new BoxApproach(target, slowPush, 200, 3).Input(state, 40).Down(Buttons.Jump) &&
            new BoxApproach(target, fastPush, 200, 3).Input(state, 40).Down(Buttons.Jump),
            "A slower push needs more physics updates before takeoff.");
        var slowLaunch = new BoxOpportunity(0, -1, 52.5f, 64, 0, 412.5f);
        var fastLaunch = new BoxOpportunity(0, 1, 52.5f, 64, 0, 3300);
        Check(slowLaunch.Patterns(state, both) == 5 && slowLaunch.Patterns(state, SearchAbilities.Jump) == 3,
            "Dash-only boxes honor the search permissions independently of walking.");
        state.Player.AirDashes = 0;
        Check(fastLaunch.Patterns(state, both) == 3, "Dash trials need a charge.");
        state.Player.AirDashes = 1;
        state.Player.DashCooldown = 1;
        Check(fastLaunch.Patterns(state, both) == 3, "Skip launches during cooldown.");
        state.Player.DashCooldown = 0;
        var left = new BoxApproach(target, slowLaunch, state.Pus, 3);
        var right = new BoxApproach(target, fastLaunch, state.Pus, 3);
        var launchLeft = left.Input(state, 40);
        var launchRight = right.Input(state, 40);
        Check(launchLeft.X == -1 && launchRight.X == 1 && launchLeft.Down(Buttons.Dash) && launchRight.Down(Buttons.Dash) &&
            !left.Input(state, 40).Down(Buttons.Dash), "Launch toward the box with a single input frame even between PUs.");
        state.Pus += 5;
        Check(!left.Input(state, 40).Down(Buttons.Jump) && right.Input(state, 40).Down(Buttons.Jump),
            "Launch force affects follow-up timing.");
        var moved = state.Copy();
        Check(moved.BoxKey == 123, "Copies keep the physics box layout.");
        moved.BoxKey++;
        Check(!SearchRoutes.ArrivalKey.From(state).Equals(SearchRoutes.ArrivalKey.From(moved)), "A pushed box makes a distinct checkpoint arrival.");
        foreach (bool jump in new[] { false, true })
        {
            var boxJob = Job(60);
            boxJob.Fps = 50; boxJob.Options.Workers = 1; boxJob.Options.GoalX = -10;
            boxJob.Start.Player.Grounded = true; boxJob.Options.Abilities = jump ? SearchAbilities.Jump : SearchAbilities.None;
            target.Restore(boxJob.Start); target.Reads = 0;
            new SectionSearch().Run(boxJob, () => false, null, _ => target);
            Check((target.Reads > 0) == jump, "Beam forwards box queries through checkpoint tracking and honors Jump permission.");
        }
        var detour = Job(); var counts = new Counts(); int publications = 0;
        var route = new SectionSearch().Run(detour, () => false, _ => publications++, j => new Sim(j, counts, 0));
        Check(route.Inputs.Length > 0, "Archive-guided Beam finds a route that initially moves away from its goal.");
        Check(route.Path.Max(p => p.Y) >= 3, "The detour actually goes around the wall.");
        Check(route.ArchiveCells > 1 && route.Algorithm == "beam", "Beam exposes its own archive and algorithm identity.");
        Check(route.Path.Length == route.Inputs.Length + 1, "Winning previews contain every movie frame.");
        Check(counts.Steps == route.SimulatedFrames, "Progress and final previews do not replay the winning route.");
        Check(counts.Captures > 0 && counts.Restores > counts.Captures, "Sibling branches reuse captured parent snapshots.");
        Check(counts.Owners.Count <= detour.Options.Workers, "Beam creates at most one world per dedicated worker.");
        Check(publications >= 2 && route.Verification == "Unverified", "Progress never substitutes for native verification.");

        var slow = Job(200); slow.Fps = 50; slow.Options.GoalX = 3; slow.Options.GoalY = 1; slow.Options.ChunkFrames = 1;
        slow.Start.Player.Position = new MotionVector(0, 1); slow.Start.Player.Grounded = true; slow.Start.Player.WallJumpLock = -1;
        slow.Parameters = new MovementParameters { RunSpeed = .1f, FramesToTopSpeed = 1, Gravity = 10, FastFallMultiplier = 1, MaxDownwardsSpeed = 100 };
        slow.Geometry = new[] { new SearchBody { MinX = -1000, MinY = -10, MaxX = 1000, MaxY = 0 } };
        var slowResult = new SectionSearch().Run(slow, () => false, null);
        Check(slowResult.Inputs.Length > 0, "Slow sub-bucket motion continues until the next spatial archive bucket: " + slowResult.Status + ", depth " + slowResult.Depth + ", nearest " + slowResult.NearestDistance + ", cells " + slowResult.ArchiveCells);

        var narrow = Job(8); narrow.Options.GoalX = 10; narrow.Options.Abilities = SearchAbilities.Jump;
        var window = new SectionSearch().Run(narrow, () => false, null, j => new Sim(j, new Counts(), 1));
        Check(window.Inputs.Length == 8, "Mixed holds retain a one-frame input window even with a six-frame hint.");
        Check(window.Inputs[2].Pressed(Buttons.Jump, window.Inputs[1]), "Jump is performed on frame three between PUs.");

        narrow.SeedInputs = Enumerable.Repeat(default(FrameInput), 8).ToArray();
        narrow.SeedInputs[2] = new FrameInput { ExactEdges = true, Press = Buttons.Jump, Release = Buttons.Jump };
        var tap = new SectionSearch().Run(narrow, () => false, null, j => new Sim(j, new Counts(), 2));
        Check(tap.Inputs.Length == 8 && tap.Inputs[2].ExactEdges && tap.Inputs[2].Press == Buttons.Jump && tap.Inputs[2].Release == Buttons.Jump,
            "Existing same-frame press/release taps survive seed evaluation and result output.");

        var optimise = Job(30); optimise.Options.GoalX = 20;
        optimise.SeedInputs = Enumerable.Repeat(new FrameInput { X = 1 }, 20).ToArray();
        var improvements = new List<int>(); bool improvingStatus = false;
        var improved = new SectionSearch().Run(optimise, () => false, update => {
            if (update.BestFrames > 0) improvements.Add(update.BestFrames);
            if (!update.Finished && update.Status == "Improving Beam route") improvingStatus = true;
        }, j => new Sim(j, new Counts(), 3));
        Check(improved.Inputs.Length == 10 && improved.Refinements > 0, "Beam improves an existing route rather than returning its first seed.");
        Check(improved.Seconds >= optimise.Options.Seconds, "A found route and a refinement plateau do not end Beam before its deadline.");
        Check(improved.Refinements > 192, "Beam continues refining beyond the old unsuccessful-attempt cutoff.");
        Check(improvingStatus && improvements.Distinct().Count() > 1, "Progress shows automatic optimization and a shorter replacement for the first route.");
        Check(improvements.Zip(improvements.Skip(1), (a, b) => b <= a).All(value => value), "The best route never gets worse while optimization continues.");
        Check(improved.Inputs.All(i => (i.Held | i.Press | i.Release) == Buttons.None), "Refinement honours disabled abilities.");
        var final = new Sim(optimise, new Counts(), 3);
        foreach (var input in improved.Inputs) Check(final.Step(input, SearchAbilities.None, out _), "A refined sequence is concrete replayable input.");
        Check(Math.Abs(final.State.Player.Position.X - optimise.Options.GoalX) <= optimise.Options.GoalRadius, "The refined route reaches the goal when replayed.");

        var blockedJob = Job(8); blockedJob.Options.Seconds = 1;
        var blockedCounts = new Counts();
        var blocked = new SectionSearch().Run(blockedJob, () => false, null, j => new Sim(j, blockedCounts, 4));
        Check(blocked.Seconds >= blockedJob.Options.Seconds && blocked.Status == "Budget reached" && blocked.Inputs.Length == 0,
            "An exhausted archive with no candidate explores until the full budget expires.");
        Check(blocked.Evaluated > 192 && blocked.Unsupported > 0, "Exploration continues to evaluate rollouts after the initial frontier is blocked.");

        var oneFrame = Job(1); oneFrame.Options.GoalX = 3; oneFrame.Options.Seconds = 1;
        var shortest = new SectionSearch().Run(oneFrame, () => false, null, j => new Sim(j, new Counts(), 3));
        Check(shortest.Inputs.Length == 1 && shortest.Seconds >= oneFrame.Options.Seconds, "A one-frame candidate also respects the requested time budget.");

        var cancelBestCounts = new Counts();
        var cancelBest = new SectionSearch().Run(optimise, () => Interlocked.Read(ref cancelBestCounts.Steps) >= 1000,
            null, j => new Sim(j, cancelBestCounts, 3));
        Check(cancelBest.Status == "Cancelled" && cancelBest.Inputs.Length > 0 && cancelBest.Finished,
            "Stopping optimization preserves the best complete unverified route already found.");

        var cancelCounts = new Counts(); var cancelJob = Job(200); cancelJob.Options.GoalX = 10000;
        var cancelled = new SectionSearch().Run(cancelJob, () => Interlocked.Read(ref cancelCounts.Steps) >= 50, null, j => new Sim(j, cancelCounts, 3));
        Check(cancelled.Status == "Cancelled" && cancelled.Finished, "Cancellation stops dedicated workers and publishes a final result.");
        Check(cancelCounts.Steps < 100, "Workers observe cancellation inside input holds.");

        var queues=new[] {Enumerable.Range(0,20).ToList(),new System.Collections.Generic.List<int>()};
        var visits=new int[20];
        using(var rendezvous=new ManualResetEventSlim())
        using(var workers=new BeamWorkers(2,()=>throw new Exception("This queue test does not need a world.")))
        {
            long stolen=workers.RunTasks(queues,true,(worker,index)=>{
                if(worker.Index==1)rendezvous.Set();
                if(worker.Index==0 && index==0 && !rendezvous.Wait(3000))throw new Exception("An idle worker never stole queued work.");
                Interlocked.Increment(ref visits[index]);
            });
            Check(stolen>0,"Idle experimental workers steal queued tasks.");
            Check(visits.All(count=>count==1),"Every work-stealing task executes exactly once.");
        }
        var stealingJob=Job();stealingJob.Options.ExperimentalWorkStealing=true;
        var stealingCounts=new Counts();
        var stealing=new SectionSearch().Run(stealingJob,()=>false,null,j=>new Sim(j,stealingCounts,0));
        Check(stealing.Inputs.Length>0 && stealing.Scheduling=="experimental work stealing","Experimental scheduling finds and labels a concrete detour candidate.");
        Check(stealingCounts.Owners.Count<=2 && stealingCounts.Restores>0,"Stealing retains fixed simulator threads and worker-owned snapshot restoration.");
        var cancellingSteal=Job(200);cancellingSteal.Options.ExperimentalWorkStealing=true;cancellingSteal.Options.GoalX=10000;
        var stealingCancelCounts=new Counts();
        var stealCancelled=new SectionSearch().Run(cancellingSteal,()=>Interlocked.Read(ref stealingCancelCounts.Steps)>=50,null,j=>new Sim(j,stealingCancelCounts,3));
        Check(stealCancelled.Finished && stealCancelled.Status=="Cancelled","Cancellation joins all experimental workers.");

        var raw = new FrameInput { Held = Buttons.Jump, ExactEdges = true, Press = Buttons.Jump };
        var joined = SectionSearch.RebaseInput(raw, default, new FrameInput { Held = Buttons.Jump });
        Check(!joined.ExactEdges && !joined.Pressed(Buttons.Jump, new FrameInput { Held = Buttons.Jump }), "A splice does not turn a continuous hold into a fresh press.");
        var sameFrame = new FrameInput { ExactEdges = true, Press = Buttons.Jump, Release = Buttons.Jump };
        var preserved = SectionSearch.RebaseInput(sameFrame, new FrameInput { Held = Buttons.Jump }, default);
        Check(preserved.Press == Buttons.Jump && preserved.Release == Buttons.Jump, "An edited join preserves explicit same-frame taps.");
        Console.WriteLine("Beam archive/refinement checks passed: " + checks);
    }
}
