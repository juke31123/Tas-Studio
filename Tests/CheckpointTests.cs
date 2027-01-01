using System;
using System.Linq;
using System.IO;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal static class CheckpointTests
{
    internal static void Run()
    {
        int count=0;
        void Check(bool value,string reason){if(!value)throw new Exception(reason);count++;}
        void Reject(Action action,string reason){try{action();}catch{count++;return;}throw new Exception(reason);}
        CrossingChecks(Check);
        var liftOptions = new SearchOptions { GoalSet = true };
        Check(!liftOptions.TryPauslifts && !Newtonsoft.Json.JsonConvert.SerializeObject(liftOptions).Contains("TryPauslifts"),
            "Existing searches keep their serialized settings until the user opts in.");
        liftOptions.TryPauslifts = true;
        liftOptions.GlitchPolicy = SearchOptions.WallclipPolicy;
        foreach (string mode in new[] { "beam", "wave" })
        {
            liftOptions.Mode = mode;
            var restored = Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(liftOptions));
            restored.Validate(0);
            Check(restored.TryPauslifts && restored.Copy().TryWallclips, "Both techniques survive the " + mode + " settings round trip.");
        }
        liftOptions.GlitchPolicy = "none";
        liftOptions.Mode = "chain";
        Reject(() => liftOptions.Validate(0), "Exhaustive chains cannot request pauslifts.");
        liftOptions.Mode = "beam";
        liftOptions.Abilities = SearchAbilities.Jump;
        Reject(() => liftOptions.Validate(0), "Pauslifts require Dash.");
        liftOptions.Abilities = SearchAbilities.Dash;
        liftOptions.Validate(0);
        var staticLift = SearchTests.FlatJob();
        staticLift.Options = liftOptions;
        Reject(() => staticLift.Validate(), "Static search cannot execute menu timing.");
        var menu = new FrameInput { Held = Buttons.Menu };
        var tap = new FrameInput { ExactEdges = true, Press = Buttons.Menu, Release = Buttons.Menu };
        Check(!PausliftPolicy.Balanced(new[] { menu, menu }, default), "Holding Menu is a single press.");
        Check(PausliftPolicy.Balanced(new[] { menu, menu, default, menu }, default), "Allow an ordinary pause and resume.");
        Check(PausliftPolicy.Balanced(new[] { menu, default, tap, tap }, menu), "Respect held inputs at the start and explicit tap edges.");
        Check(!PausliftPolicy.Balanced(new[] { tap }, default), "Reject a missing resume even with explicit edges.");
        var liftRoute = new CheckpointRoute(liftOptions);
        var pausedAtFinish = new SearchState { MenuOpen = true };
        Check(liftRoute.AdvanceState(0, pausedAtFinish.Copy()) == 0, "A paused arrival requires a resume.");
        pausedAtFinish.Checkpoint = 1;
        Check(!liftRoute.Finished(pausedAtFinish), "A search cannot finish with the game menu open.");
        pausedAtFinish.MenuOpen = false;
        Check(liftRoute.Finished(pausedAtFinish), "An arrival can finish on the frame that closes the menu.");
        var level = new LevelPair { ComponentId = 123,
            Start = LevelPair.Point(4, false, 10, 0, 3, 10),
            Finish = LevelPair.Point(4, true, 30, 0, 9, 2) };
        var via = new SearchCheckpoint { X = 16, Radius = 1 };
        var linked = LevelPair.Select(new[] { via }, level);
        linked.Insert(LevelPair.InsertIndex(linked), new SearchCheckpoint { X=20, Radius=1 });
        var points = linked.ToArray();
        Check(points.Length == 4 && points[1].X == 16 && points[2].X == 20 && points[3].Gate.Finish,
            "Linking keeps intermediate points and inserts before the exit.");
        Check(LevelPair.Select(points, null).Count == 2 && LevelPair.Select(points, level).Count == 4,
            "Changing or unlinking levels keeps the intermediate route.");
        var levelOptions = new SearchOptions { Checkpoints = points };
        var gateRoute = new CheckpointRoute(levelOptions);
        Check(gateRoute.Advance(0, new MotionVector(10,0)) == 0, "Proximity alone cannot start the timer.");
        Check(gateRoute.Advance(0, new MotionVector(14,0), CourseSignal.Tracking) == 1, "An already active level counts at the search start.");
        Check(gateRoute.Advance(1, new MotionVector(30,0), CourseSignal.Finished) == 1, "The finish cannot skip a via.");
        Check(gateRoute.Advance(2, new MotionVector(20,0), CourseSignal.Inactive) == 0, "A reset loses the previous attempt's progress.");
        Check(gateRoute.Advance(3, new MotionVector(30,0), CourseSignal.Tracking) == 3, "The finish requires the game's success event.");
        Check(gateRoute.Advance(3, new MotionVector(39,4), CourseSignal.Finished) == 4, "A real contact counts outside the trigger center.");
        var live = new VerificationDiagnostics(0, 3, null);
        live.Observe(gateRoute, 0, new MotionVector(10,0), true, CourseSignal.Tracking);
        live.Observe(gateRoute, 1, new MotionVector(16,0), true, CourseSignal.Tracking);
        live.Observe(gateRoute, 2, new MotionVector(20,0), true, CourseSignal.Tracking);
        live.Observe(gateRoute, 3, new MotionVector(30,0), false, CourseSignal.Finished);
        Check(live.CheckpointsReached == 3 && live.DeathFrame.HasValue, "Dying on the exit cannot verify a run.");
        var mismatch = levelOptions.Copy();
        mismatch.Checkpoints[3].Gate.Course = 5;
        Reject(() => LevelPair.ValidateRoute(mismatch.Checkpoints), "Never link a different level's finish.");
        Reject(() => LevelPair.ValidateRoute(new[] { level.Start, via }), "Reject missing exits.");
        Reject(() => LevelPair.ValidateRoute(new[] { level.Start, level.Start, level.Finish }), "Reject extra level triggers.");
        Reject(() => LevelPair.Resolve(points, Array.Empty<LevelPair>()), "Reject a layout if a level disappeared.");
        var layoutFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tasmap");
        try
        {
            SearchFiles.Write(layoutFile, CheckpointLayout.Capture("area", levelOptions));
            level.ComponentId = 456;
            var reopened = CheckpointLayout.Read(layoutFile).Apply("area", new SearchOptions());
            Check(LevelPair.Resolve(reopened.Checkpoints, new[] {level}).ComponentId == 456 &&
                reopened.GoalX == 30 && reopened.Checkpoints[0].Gate.HalfHeight == 10,
                "Layouts rebind to current scene instances without storing transient IDs.");
            reopened.Checkpoints[0].X += 1;
            Reject(() => LevelPair.Resolve(reopened.Checkpoints, new[] {level}), "Reject a moved or stale gate.");
        }
        finally { if (File.Exists(layoutFile)) File.Delete(layoutFile); }
        var job=SearchTests.FlatJob();
        job.Options.Checkpoints=new[]{new SearchCheckpoint{X=5,Y=1,Radius=1},new SearchCheckpoint{X=-3,Y=1,Radius=1},new SearchCheckpoint{X=10,Y=1,Radius=1}};
        var route=new CheckpointRoute(job.Options);
        var saved = job.Options.Copy();
        saved.ForbiddenZones = new[] { ForbiddenZone.Between(new MotionVector(-10,-5), new MotionVector(8,0)) };
        string identity = CheckpointLayout.Identity(new TasStartSetup { Course=4 }, "World");
        var layout = CheckpointLayout.Capture(identity, saved);
        string file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".tasmap");
        try
        {
            SearchFiles.Write(file, layout);
            saved.Checkpoints[0].X = 77;
            var activeOptions = new SearchOptions { Seconds=89, StartFrame=156 };
            var loaded = CheckpointLayout.Read(file).Apply(identity, activeOptions);
            Check(loaded.Checkpoints.Length == 3 && loaded.Checkpoints[0].X == 5 && loaded.Checkpoints[1].X == -3 &&
                loaded.GoalSet && loaded.GoalX == 10 && loaded.GoalRadius == 1, "Save and restore ordered, independent checkpoints and finish.");
            Check(loaded.StartFrame == 156 && loaded.Seconds == 89 && loaded.ForbiddenZones.SequenceEqual(saved.ForbiddenZones),
                "Restore forbidden zones but keep the author's current settings.");
            Reject(()=>layout.Apply("another course", activeOptions),"Course mismatch must leave the active map alone.");
            var custom = new TasStartSetup { CustomMapId="map", CustomMapHash="a" };
            var original = CheckpointLayout.Identity(custom, "World");
            custom.CustomMapHash="b";
            Check(original!=CheckpointLayout.Identity(custom, "World"),"Custom-map layouts belong to a specific map revision.");
            layout.Points[0].Radius = float.NaN;
            Reject(()=>layout.Apply(identity, activeOptions),"Reject invalid coordinates before changing a map.");
            File.WriteAllText(file,"{}");
            Reject(()=>CheckpointLayout.Read(file),"Missing checkpoint map fields.");
        }
        finally { if (File.Exists(file)) File.Delete(file); }

        foreach (bool right in new[] { true, false })
        {
            int side = right ? 1 : -1;
            var startSample = new RouteSample { Right=!right, X=0, Y=50, Position=new MotionVector(30,0) };
            var turn = new RouteSample { Right=right, X=side*162, Y=29, BodyX=0, Position=new MotionVector(35,0) };
            var jump = new RouteSample { Right=!right, Recent=true, Y=805, Position=new MotionVector(36,21) };
            var movie = new Movie { MapStart=startSample };
            foreach(var sample in new[]{turn,turn,jump,jump,startSample,turn,jump})
                movie.Frames.Add(new MovieFrame { FixedTicks=1, MapSample=sample });
            var recorded = RouteTimeline.Recorded(movie.CopyForEdit(),7);
            Check(recorded.Path.Length==8 && recorded.Path[0].X==30 && recorded.Path[3].Y==21, "History includes start and final frame positions.");
            Check(recorded.Markers.Select(m=>m.Cursor).SequenceEqual(new[]{1,3,6,7}) &&
                recorded.Markers.Count(m=>m.Wallclip)==2, "Two wallclip takeoffs in either direction and no duplicates on held jump.");
            var missed = new RouteMarkers(startSample);
            missed.Observe(1,turn,1); missed.Observe(6,jump,3);
            Check(missed.Finish().Length==1 && !missed.Finish()[0].Wallclip,"A later unrelated jump does not mark a missed turn.");
            var used = new RouteMarkers(startSample);
            turn.Air=1; used.Observe(1,turn,1); used.Observe(2,jump,1);
            Check(used.Finish().Length==1 && !used.Finish()[0].Wallclip,"Air jump consumption excludes a clip.");
            Timeline.Replace(movie,1,1,new FrameInput { X=1 });
            Check(!movie.Frames[1].MapSample.HasValue && movie.Frames[0].MapSample.HasValue,"Discard stale positions when editing the path.");
        }
        var detailed = SearchRoutes.Preview(new MotionVector[1001],0,123,1000,false,inputs:new FrameInput[1000]);
        Check(detailed.Path.Length==1001,"Long partial routes retain frame-accurate timeline data.");
        Check(route.Advance(0,new MotionVector(10,1))==0,"Touching the finish first does not skip earlier checkpoints.");
        Check(route.Advance(0,new MotionVector(5,1))==1,"First checkpoint advances the trajectory.");
        Check(route.Advance(1,new MotionVector(10,1))==1,"Later checkpoints remain locked until their predecessor is visited.");
        Check(route.Advance(1,new MotionVector(-3,1))==2 && route.Advance(2,new MotionVector(10,1))==3,"Ordered checkpoints can finish after a reversal.");
        var copy=job.Options.Copy();copy.Checkpoints[0].X=99;
        Check(job.Options.Checkpoints[0].X==5,"Mailbox option copies do not alias mutable point coordinates.");
        var sim=new RouteSearchSimulation(new StaticPlatformSimulation(job),route);
        var initial=sim.CaptureBranch();
        for(int i=0;i<7;i++)sim.Step(new FrameInput{X=1},SearchAbilities.None,out _);
        Check(sim.State.Checkpoint==1,"Per-frame stepping updates route progress.");
        var progressed=sim.CaptureBranch();
        sim.RestoreBranch(initial);Check(sim.State.Checkpoint==0,"Restoring a branch also restores its checkpoint index.");
        sim.RestoreBranch(progressed);Check(sim.State.Checkpoint==1,"A later branch retains its own completed checkpoints.");
        var other=new RouteSearchSimulation(new StaticPlatformSimulation(job),route);
        Reject(()=>other.RestoreBranch(initial),"Checkpoint snapshot tokens must remain worker-local.");
        var ending=sim.State.Copy();ending.Checkpoint=route.Count;ending.Player.Position=new MotionVector(-20,1);
        Check(!route.Finished(ending),"A chain that leaves the finish after touching it is not a valid endpoint.");
        job.Options.Mode="chain";job.Options.Chain="R:6-6; L:9-9; R:13-13";
        var chain=new ChainSearch().Run(job,()=>false,null);
        Check(chain.BestFrames>0 && chain.CheckpointsReached==3 && chain.CheckpointCount==3,"Chain enumeration honours all checkpoints across a turnback.");
        job.Options.Mode="beam";job.Options.Seconds=1;job.Options.Workers=2;job.Options.BeamWidth=32;
        job.SeedInputs=chain.Inputs;
        var beam=new SectionSearch().Run(job,()=>false,null);
        Check(beam.BestFrames>0 && beam.CheckpointsReached==3,"Beam archive and refinement preserve checkpoint progress.");
        var replay=new RouteSearchSimulation(new StaticPlatformSimulation(job),route);
        foreach(var input in beam.Inputs)Check(replay.Step(input,job.Options.Abilities,out _),"Checkpoint candidate replays.");
        Check(route.Finished(replay.State),"Returned candidate hits every circle in order and finishes in the last.");
        var overlap=new CheckpointRoute(new SearchOptions{Checkpoints=new[]{new SearchCheckpoint{Radius=1},new SearchCheckpoint{Radius=2}}});
        Check(overlap.Advance(0,default)==2,"Overlapping ordered checkpoints can be reached on the same frame.");
        job.Options.Checkpoints=new[]{new SearchCheckpoint{X=float.NaN}};Reject(job.Validate,"Non-finite checkpoint rejected.");
        job.Options.Checkpoints=new SearchCheckpoint[]{null};Reject(job.Validate,"Missing checkpoint rejected.");
        job.Options.Checkpoints=Enumerable.Range(0,65).Select(_=>new SearchCheckpoint()).ToArray();Reject(job.Validate,"Checkpoint count is bounded.");

        var restricted = SearchTests.FlatJob();
        restricted.Options.ForbiddenZones = new[] { ForbiddenZone.Between(new MotionVector(5.2f, 1.1f), new MotionVector(4.8f, .9f)) };
        var protectedRoute = new CheckpointRoute(restricted.Options);
        Check(protectedRoute.BlockedBy(new MotionVector(4, 1), new MotionVector(6, 1)) == "Entered forbidden zone 1.",
            "A fast frame crossing a thin zone is blocked with both endpoints outside.");
        Check(protectedRoute.BlockedBy(new MotionVector(5, 1), new MotionVector(5, 1)) != null &&
            protectedRoute.BlockedBy(new MotionVector(4, .9f), new MotionVector(6, .9f)) != null,
            "The interior and boundary of a forbidden zone are blocked.");
        Check(protectedRoute.BlockedBy(new MotionVector(4, 2), new MotionVector(6, 2)) == null &&
            protectedRoute.BlockedBy(new MotionVector(4, 1), new MotionVector(6, 2)) == null,
            "Parallel paths and near-corner misses remain allowed.");
        var zoneCopy = restricted.Options.Copy();
        zoneCopy.ForbiddenZones[0].MinX = -1;
        Check(restricted.Options.ForbiddenZones[0].MinX == 4.8f, "Search option snapshots own their forbidden zones.");
        var bad = restricted.CopyForSearch();
        bad.Start.Player.Position = new MotionVector(5, 1);
        Reject(bad.Validate, "A search cannot begin inside a forbidden zone.");
        bad = restricted.CopyForSearch();
        bad.Options.ForbiddenZones[0].MaxX = float.PositiveInfinity;
        Reject(bad.Validate, "Unbounded forbidden zones are rejected.");
        bad.Options.ForbiddenZones = new ForbiddenZone[SearchOptions.MaxForbiddenZones + 1];
        Reject(bad.Validate, "Forbidden zone count is bounded.");

        restricted.Options.ForbiddenZones = new[] { ForbiddenZone.Between(new MotionVector(4.8f, -100), new MotionVector(5.2f, 100)) };
        restricted.Options.Mode = "chain";
        restricted.Options.Chain = "R:10-10";
        var blockedChain = new ChainSearch().Run(restricted, () => false, null);
        Check(blockedChain.Inputs.Length == 0, "Exhaustive search rejects the crossing.");
        restricted.Options.Mode = "beam";
        restricted.Options.Seconds = 1;
        restricted.SeedInputs = Enumerable.Repeat(new FrameInput { X = 1 }, 10).ToArray();
        restricted.ImproveRoute = true;
        var blockedBeam = CheckpointSearch.Run(restricted, () => false, null, null,
            (search, cancel, progress, factory) => new SectionSearch().Run(search, cancel, progress, factory));
        Check(blockedBeam.Inputs.Length == 0 && blockedBeam.ImprovementBaselineFrames == 0,
            "Beam and Improve Run both reject a forbidden crossing in the seed.");
        Console.WriteLine("Checkpoint route checks passed: "+count);
    }

    // Predictable ten-unit movement lets this test isolate the first seed
    // batch from the usual randomized search and its wall-clock budget.
    private sealed class Grid : ISearchSimulation
    {
        public SearchState State { get; private set; }
        public Grid(SearchJob job) { Restore(job.Start); }
        public void Restore(SearchState state) => State = state.Copy();
        public bool Step(FrameInput input, SearchAbilities allowed, out string reason)
        {
            State.Player.Position += new MotionVector(input.X * 10, input.Y * 10);
            State.Previous = input;
            reason = null;
            return true;
        }
    }

    private static void CrossingChecks(Action<bool,string> check)
    {
        RouteCrossings Scan(params (int X, int Y)[] points) =>
            RouteCrossings.Find(points.Select(p => new MotionVector(p.X,p.Y)).ToArray());
        check(Scan((0,0),(2,2),(0,2),(2,0)).Count == 1, "Detect a crossing between sampled frames.");
        check(Scan((0,0),(2,0),(3,1),(1,1),(1,0),(1,0),(1,-1)).Count == 1,
            "A crossing at a repeated PU sample counts once.");
        check(Scan((0,0),(2,0),(3,1),(1,1),(1,0),(0,1)).Count == 0 &&
            Scan((0,0),(1,0),(1,0),(0,0),(2,0)).Count == 0 &&
            Scan((0,0),(2,0),(3,1),(1,0)).Count == 0, "Touches, reversals and endpoint landings are not crossings.");
        var job = SearchTests.FlatJob(144);
        job.ImproveRoute = true;
        job.Start.Player.Position = default;
        var finish = new SearchCheckpoint { X=10, Y=-20, Radius=1 };
        job.Options.Checkpoints = new[] { finish };
        var right = new FrameInput { X=1 };
        var down = new FrameInput { Y=-1 };
        job.SeedInputs = new[] { right, right, new FrameInput { Y=1 }, new FrameInput { X=-1 }, down, down, down };
        string original = SearchFiles.Hash(job.SeedInputs);
        var hash = SearchFiles.Hash(job.Options);
        SearchResult SeedPass() => CheckpointSearch.Run(job, () => false, null, j => new Grid(j),
            (search, cancel, progress, factory) => {
                bool done = false;
                return new SectionSearch().Run(search, () => done, _ => done = true, factory);
            });
        var off = SeedPass();
        check(off.BestFrames == 7 && off.Evaluated == 1 && off.SelectedCrossings == null, "Default seed pass is unchanged.");
        job.AvoidCrossings = true;
        var on = SeedPass();
        check(on.SelectedCrossings == 1 && on.ResultCrossings == 0 && on.CrossingEdits > 0 &&
            on.Evaluated == 1 + on.CrossingEdits && on.Inputs.SequenceEqual(new[]{right,down,down}),
            "Resimulated shortcuts can remove a real loop and shorten the selected run.");
        check(on.ImprovementBaselineFrames == 7 && on.Routes.Any(r => r.SelectedSeed && r.Inputs.SequenceEqual(job.SeedInputs)) &&
            SearchFiles.Hash(job.SeedInputs) == original && SearchFiles.Hash(job.Options) == hash,
            "The original selection and verification options survive shortcut search.");
        check(SeedPass().Inputs.SequenceEqual(on.Inputs), "The same input and budget give the same shortcut batch.");
        var straight = new[] { right, default, default, default, default, down, down };
        SearchResult Tied() => CheckpointSearch.Run(job, () => false, null, j => new Grid(j),
            (search, cancel, progress, factory) => {
                search.Routes.Offer(1,0,straight.Length,straight.Length,default,() => straight);
                return off.Copy();
            });
        check(Tied().Inputs.SequenceEqual(off.Inputs), "A cleaner tie cannot replace the original selection.");
        job.SeedInputs = new FrameInput[1].Concat(off.Inputs).ToArray();
        var tie = Tied();
        check(tie.Inputs.SequenceEqual(straight) && tie.ResultCrossings == 0 && tie.Routes[0].Winner &&
            tie.Routes[0].Path.SequenceEqual(tie.Path) && tie.Routes.Any(r => !r.Winner && r.Inputs.SequenceEqual(off.Inputs)),
            "Among equal faster finishes, prefer the non-crossing route and preserve the other preview.");
        job.SeedInputs = off.Inputs;
        job.Options.Checkpoints = new[] { new SearchCheckpoint { X=20, Y=10, Radius=1 }, finish };
        var required = SeedPass();
        check(required.SelectedCrossings == 1 && required.ResultCrossings == 1 && required.Inputs.SequenceEqual(job.SeedInputs),
            "A necessary loop wins over cuts that omit a checkpoint.");
        var steers = RouteCrossings.Find(off.Path).Shortcuts(off.Inputs,default,144,off.Path,new CheckpointRoute(job.Options));
        check(steers.Any(s => s.Length == off.Inputs.Length && !s.SequenceEqual(off.Inputs) &&
            s.Select(i => i.Y).SequenceEqual(off.Inputs.Select(i => i.Y))), "Keep checkpoint loops intact while testing steering.");
        job.AvoidCrossings = false;
        check(SeedPass().Evaluated == 1, "Turning the option back off discards all shortcut seeds.");
        var edges = (FrameInput[])job.SeedInputs.Clone();
        edges[4].Held = Buttons.Jump;
        edges[5].ExactEdges = true; edges[5].Release = Buttons.Jump;
        var cuts = RouteCrossings.Find(off.Path).Shortcuts(edges,default,144,off.Path,
            new CheckpointRoute(new SearchOptions { Checkpoints = new[]{finish} }));
        check(!cuts[0][1].Released(Buttons.Jump,cuts[0][0]) && edges[5].ExactEdges, "Recompute edges at the shortcut join.");
    }
}
