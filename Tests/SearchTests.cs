using System;
using System.IO;
using System.Linq;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal static class SearchTests
{
    public static SearchJob FlatJob(int fps = 50) => new SearchJob {
        Fps = fps, MovieHash = "test", HalfWidth = 1, HalfHeight = 1,
        Options = new SearchOptions { GoalSet = true, GoalX = 10, GoalY = 1, GoalRadius = 1, Horizon = 40, Seconds = 10,
            Workers = 2, Abilities = SearchAbilities.None, ChunkFrames = 1, BeamWidth = 32 },
        Start = new SearchState { Player = new PlayerMotion { Position = new MotionVector(0, 1), Grounded = true, WallJumpLock = -1 }, Phase = FrameTiming.InitialPhase(fps) },
        Parameters = new MovementParameters { RunSpeed = 5, FramesToTopSpeed = 1, Gravity = 10, MaxDownwardsSpeed = 100, FastFallMultiplier = 1 },
        Geometry = new[] { new SearchBody { MinX = -100, MaxX = 100, MinY = -10, MaxY = 0 } }
    };
    public static void Run()
    {
        int count = 0;
        void Check(bool value, string message) { if (!value) throw new Exception(message); count++; }
        void Reject(Action action, string message) { try { action(); } catch { count++; return; } throw new Exception("Expected rejection: " + message); }
        void CheckMirroredTrials(FrameInput[][] right, FrameInput[][] left, string message)
        {
            Check(right.Length > 0 && right.Length == left.Length && right.Zip(left, (rightTrial, leftTrial) =>
                rightTrial.Length == leftTrial.Length && rightTrial.Zip(leftTrial, (r, l) =>
                    r.X == -l.X && r.Y == l.Y && r.Held == l.Held && r.ExactEdges == l.ExactEdges &&
                    r.Press == l.Press && r.Release == l.Release).All(match => match)).All(match => match), message);
        }
        string path = Path.Combine(Path.GetTempPath(), "tas-search-" + Guid.NewGuid().ToString("N"));
        try
        {
            var job = FlatJob(); job.Validate();
            var bad = FlatJob(); bad.Options.GoalX = float.NaN; Reject(bad.Validate, "Non-finite goal");
            bad = FlatJob(); bad.Options.Workers = 0; Reject(bad.Validate, "Zero workers");
            bad = FlatJob(); bad.Options.GlitchPolicy = "all"; Reject(bad.Validate, "Unsupported glitch simulation");
            bad = FlatJob(); bad.Options.GlitchPolicy = SearchOptions.WallclipPolicy; bad.Options.Abilities = SearchAbilities.Jump;
            bad.Options.Validate(0);
            Reject(bad.Validate, "Wallclip trials need the game-code simulator");
            bad.Options.Mode = "chain";
            Reject(() => bad.Options.Validate(0), "Exhaustive search preserves the authored chain");
            bad.Options.Mode = "beam"; bad.Options.Abilities = SearchAbilities.None;
            Reject(() => bad.Options.Validate(0), "Wallclip trials respect the Jump permission");
            DoubleWallclipChecks(Check, CheckMirroredTrials);
            foreach (int fps in new[] { 30, 50, 144, 280 })
            {
                double phase = FrameTiming.InitialPhase(fps);
                var rightWall = WallclipInputs.ForWall(1, true, -1, fps, phase, 1, 5).ToArray();
                Check(rightWall.Length > 0 && rightWall.All(rows => rows.Length <= 5 && !rows[0].Down(Buttons.Jump) &&
                    rows.Skip(1).Any(i => i.Down(Buttons.Jump))), "Each trial releases and re-presses Jump within its frame budget");
                foreach (bool heldJump in new[] { false, true })
                {
                    var right = WallclipInputs.Reclip(1, 0, heldJump, fps, phase, 1, 2, 9, 23, 150).ToArray();
                    var left = WallclipInputs.Reclip(-1, 0, heldJump, fps, phase, 1, 2, 9, 23, 150).ToArray();
                    CheckMirroredTrials(right, left, $"Repeat wallclip steering mirrors at {fps} FPS");
                    Check(right.Length <= 8 && right.All(rows =>
                    {
                        int turn = Array.FindIndex(rows, row => row.X > 0);
                        return rows.Length <= 150 && rows[0].X == -1 && turn > 0 &&
                            rows.Take(turn).All(row => row.X <= 0) && rows.Skip(turn).All(row => row.X == 1) &&
                            (rows[turn].Pressed(Buttons.Jump, rows[turn - 1]) ||
                                rows[turn + 1].Pressed(Buttons.Jump, rows[turn])) &&
                            rows.All(row => (row.Held & ~Buttons.Jump) == 0 && !row.ExactEdges);
                    }), $"Repeat trials steer out, turn back, and re-press Jump at {fps} FPS");
                    Check(right.Any(rows =>
                    {
                        int turn = Array.FindIndex(rows, row => row.X > 0);
                        return turn > 1 && rows.Skip(1).Take(turn - 1).All(row => row.X == 0) &&
                            rows[turn].Pressed(Buttons.Jump, rows[turn - 1]) &&
                            (!heldJump || rows.Take(turn - 1).All(row => row.Down(Buttons.Jump)));
                    }), $"A one-frame turn-out can preserve the rise and jump on the return turn at {fps} FPS");
                    var alreadyAway = WallclipInputs.Reclip(-1, 0, heldJump, fps, phase, 1, 2, 9, 23, 150, facingAway: true);
                    Check(alreadyAway.Any(rows =>
                    {
                        int turn = Array.FindIndex(rows, row => row.X < 0);
                        return turn > 1 && rows.Take(turn).All(row => row.X == 0) &&
                            rows[turn].Pressed(Buttons.Jump, rows[turn - 1]);
                    }), $"Facing away already allows a neutral ascent before a left-wall reclip at {fps} FPS");
                }
                foreach (bool launch in new[] { false, true })
                {
                    var rightSetups = WallclipInputs.Setups(1, launch, true, fps, phase, 1, 3, 5, 8, 65).ToArray();
                    var leftSetups = WallclipInputs.Setups(-1, launch, true, fps, phase, 1, 3, 5, 8, 65).ToArray();
                    CheckMirroredTrials(rightSetups, leftSetups, $"Active wallclip setups mirror at {fps} FPS");
                    Check(rightSetups.All(rows => {
                        int away = Array.FindIndex(rows, row => row.X < 0);
                        int toward = Array.FindIndex(rows, away + 1, row => row.X > 0);
                        return rows.Length <= 65 && rows[0].X == 1 && away > 0 && toward > away &&
                            !rows[toward].Down(Buttons.Jump) &&
                            rows.Skip(toward + 1).Any(row => row.Down(Buttons.Jump)) &&
                            rows.Take(away).Any(row => row.Down(Buttons.Jump)) && rows[0].Down(Buttons.Jump) != launch;
                    }), $"Wallclip setup lines up, turns away, returns and re-presses Jump at {fps} FPS");
                }
                var crossUnder = WallclipInputs.CrossUnder(1, true, true, fps, phase, 1, 4, 9, 80).ToArray();
                CheckMirroredTrials(crossUnder, WallclipInputs.CrossUnder(-1, true, true, fps, phase, 1, 4, 9, 80).ToArray(),
                    $"Overhang approaches mirror at {fps} FPS");
                Check(crossUnder.All(rows => {
                    int turn = Array.FindIndex(rows, row => row.X < 0);
                    return turn > 1 && rows[0].X == 1 && !rows[0].Down(Buttons.Jump) &&
                        rows.Take(turn).Any(row => row.X == 0 && row.Down(Buttons.Jump)) &&
                        !rows[turn].Down(Buttons.Jump) && rows[turn + 1].Down(Buttons.Jump);
                }), $"Overhang trials cross beneath the wall, slow down, and jump back into its far face at {fps} FPS");
                foreach (bool facingRight in new[] { false, true })
                {
                    CheckMirroredTrials(WallclipInputs.ForWall(1, facingRight, -1, fps, phase, 1, 40).ToArray(),
                        WallclipInputs.ForWall(-1, !facingRight, -1, fps, phase, 1, 40).ToArray(),
                        $"Short wallclip trials mirror at {fps} FPS with initial facing right={facingRight}");
                    foreach (int travelPus in new[] { 0, 2 })
                    {
                        CheckMirroredTrials(WallclipInputs.Approach(1, facingRight, -1, true, fps, phase, 1, travelPus, 5, 40).ToArray(),
                            WallclipInputs.Approach(-1, !facingRight, -1, true, fps, phase, 1, travelPus, 5, 40).ToArray(),
                            $"Wallclip approaches mirror at {fps} FPS with initial facing right={facingRight} and {travelPus} travel PUs");
                    }
                }
            }
            Check(!WallclipInputs.ForWall(1, true, 0, 144, 0, 1, 1).Any(), "One frame cannot contain a turn and new jump press");
            Check(!WallclipInputs.ForWall(1, true, 0, 144, 0, 0, 10).Any(), "No wallclip trials while the game clock is frozen");
            Check(!WallclipInputs.Reclip(1, 0, true, 144, 0, 0, 1, 8, 24, 150).Any() &&
                !WallclipInputs.Reclip(1, 0, true, 144, 0, 1, 1, 8, 24, 2).Any(),
                "Repeat wallclips require a running clock and room for both turns and a press");
            float close = WallclipInputs.ClearanceCost(1, 100, 99, 0);
            Check(close == WallclipInputs.ClearanceCost(-1, -100, -99, 0), "Wall clearance is symmetric");
            Check(close < WallclipInputs.ClearanceCost(1, 100, 95, 0), "A closer hitbox edge ranks first");
            Check(close < WallclipInputs.ClearanceCost(1, 100, 99, -100), "Outward drift hurts a close wall approach");
            Check(close < WallclipInputs.ClearanceCost(1, 100, 101, 0), "Pushing the back into the wall hurts the ascent");
            Check(float.IsPositiveInfinity(WallclipInputs.ClearanceCost(1, 100, float.NegativeInfinity, 0)),
                "A missing collider edge does not rank as a close approach");
            Check(!WallclipInputs.Setups(1, true, false, 144, 0, 1, 3, 5, 8, 5).Any(),
                "Wallclip setups require room for the second jump within the remaining frame budget");
            Check(WallclipInputs.ForWall(1, false, 0, 144, 0, 1, 5).First()[0].X == 1,
                "The direct wallclip trial turns toward the wall when the player starts facing away");
            bad = FlatJob(); bad.Geometry[0].MinX = float.NegativeInfinity; Reject(bad.Validate, "Bad geometry");
            bad = FlatJob(); bad.Options.DisabledUpgrades = (SearchUpgrades)16; Reject(bad.Validate, "Unknown ability restriction");
            var beforeAbilityUse = new AbilityResources { Dashes = 2, BlueBlocksActive = false };
            var verticalDash = new AbilityResources { Dashes = 1, VerticalDash = true, BlueBlocksActive = false };
            var horizontalDash = new AbilityResources { Dashes = 1, BlueBlocksActive = false };
            var swapped = new AbilityResources { Dashes = 1, BlueBlocksActive = true };
            var abilities = new SearchOptions();
            Check(verticalDash.DisabledUse(beforeAbilityUse, abilities) == null, "Old options still allow omni dash");
            abilities.DisabledUpgrades = SearchUpgrades.OmniDash;
            Check(verticalDash.DisabledUse(beforeAbilityUse, abilities)?.Contains("Omni dash") == true, "Reject vertical or diagonal dash when restricted");
            Check(horizontalDash.DisabledUse(beforeAbilityUse, abilities) == null, "Omni dash restriction preserves horizontal dash");
            Check(verticalDash.DisabledUse(verticalDash, abilities) == null, "An ongoing dash from the start state is allowed");
            Check(new AbilityResources { Dashes = 1, VerticalDash = true }.DisabledUse(horizontalDash, abilities) != null, "Reject late vertical dash aim");
            abilities.DisabledUpgrades = SearchUpgrades.BlockSwap;
            Check(swapped.DisabledUse(beforeAbilityUse, abilities)?.Contains("Block swap") == true, "Reject automatic block swap when dashing");
            Check(horizontalDash.DisabledUse(beforeAbilityUse, abilities) == null, "Dash without a block swap is permitted");
            SearchFiles.Write(Path.Combine(path, "abilities.json"), abilities);
            Check(SearchFiles.Read<SearchOptions>(Path.Combine(path, "abilities.json")).DisabledUpgrades == SearchUpgrades.BlockSwap,
                "The worker receives the saved upgrade restrictions");
            using (var gpu = new BeamGpuCompatibility())
            {
                Check(!gpu.Supported, "GPU support is disabled until checked");
                gpu.Check(Path.Combine(path, "missing-worker.exe"));
                Check(System.Threading.SpinWait.SpinUntil(() => !gpu.Pending, 3000), "Missing GPU worker probe completes");
                Check(!gpu.Supported && gpu.Status.Contains("worker is missing"), "GPU stays disabled when the probe cannot run");
            }
            var simulator = new StaticPlatformSimulation(job); var snapshot = simulator.State.Copy();
            for (int i = 0; i < 8; i++) Check(simulator.Step(new FrameInput { X = 1 }, SearchAbilities.None, out _), "Flat static rollout advances");
            var endpoint = simulator.State.Copy(); simulator.Restore(snapshot);
            for (int i = 0; i < 8; i++) simulator.Step(new FrameInput { X = -1 }, SearchAbilities.None, out _);
            simulator.Restore(snapshot);
            for (int i = 0; i < 8; i++) simulator.Step(new FrameInput { X = 1 }, SearchAbilities.None, out _);
            Check(SearchFiles.Hash(simulator.State) == SearchFiles.Hash(endpoint), "Offline branch restore does not depend on intervening candidates");
            Check(snapshot.Player.Position.X == 0 && snapshot.Player.Grounded, "Snapshots do not alias mutable candidate player state");
            var result = new SectionSearch().Run(job, () => false, _ => { });
            Check(result.Finished && result.BestFrames > 0 && result.Inputs.Length == result.BestFrames, "External beam search finds a static ground route");
            Check(result.Verification == "Unverified" && result.Message.Contains("not exhaustive"), "Offline result never claims native verification or global optimality");
            var chainJob = FlatJob(); chainJob.Options.Mode = "chain"; chainJob.Options.Chain = "R:1-20";
            var chain = InputChain.Parse(chainJob.Options.Chain, chainJob.Options.Abilities, chainJob.Options.Horizon);
            Check(InputChain.Combinations(chain) == 20, "Finite chain has countable bounded choices");
            var chainResult = new ChainSearch().Run(chainJob, () => false, null);
            Check(chainResult.Evaluated == 20 && chainResult.BestFrames > 0 && chainResult.Finished, "Exhaustive chain enumeration tests every configured duration");
            Check(chainResult.Message.Contains("enumeration complete") && chainResult.Verification == "Unverified", "Enumeration completeness does not certify native physics");
            Reject(() => InputChain.Parse("R+Dash:1-2", SearchAbilities.None, 40), "Chains honour disabled actions");
            Reject(() => InputChain.Parse("R:0-2", SearchAbilities.None, 40), "Chains reject zero-length actions");
            Reject(() => InputChain.Parse("R:1-999999", SearchAbilities.None, 40), "Chains enforce finite horizon bounds");
            job.Options.Workers = 1;
            var serial = new SectionSearch().Run(job, () => false, null);
            Check(SearchFiles.Hash(result.Inputs) == SearchFiles.Hash(serial.Inputs), "Fixed search order yields same route with one or two workers");
            simulator.Restore(job.Start);
            foreach (var input in result.Inputs) Check(simulator.Step(input, SearchAbilities.None, out _), "Returned input route replays outside Unity");
            Check(Math.Abs(simulator.State.Player.Position.X - job.Options.GoalX) <= job.Options.GoalRadius, "Returned route reaches requested goal");
            var cancelled = new SectionSearch().Run(job, () => true, null);
            Check(cancelled.Status == "Cancelled" && cancelled.Inputs.Length == 0 && cancelled.Finished, "Cooperative cancel preserves incomplete status");
            var obstacle = FlatJob(); obstacle.Geometry = obstacle.Geometry.Concat(new[] { new SearchBody { Id = "mover", Kind = "unsupported", MinX = -2, MaxX = 2, MinY = .1f, MaxY = 4 } }).ToArray();
            var rejected = new SectionSearch().Run(obstacle, () => false, null);
            Check(rejected.BestFrames == -1 && rejected.Unsupported > 0, "Unknown interactions cannot become pass-through solver shortcuts");
            var polygon = FlatJob(); polygon.Start.Player.Position = new MotionVector(10, 1);
            polygon.Geometry = polygon.Geometry.Concat(new[] { new SearchBody { Id = "triangle", Kind = "hazard", MinX = -50, MaxX = 50, MinY = -50, MaxY = 50,
                Vertices = new[] { new MotionVector(-50, -50), new MotionVector(50, -50), new MotionVector(-50, 50) } } }).ToArray();
            var triangle = new StaticPlatformSimulation(polygon);
            Check(triangle.Step(default, SearchAbilities.None, out _), "Polygon hazard uses its actual outline rather than killing anywhere inside its bounding box");
            var menu = new StaticPlatformSimulation(job);
            Check(!menu.Step(new FrameInput { Held = Buttons.Menu }, SearchAbilities.None, out var menuReason) && menuReason != null, "Unsupported menu input is explicit");
            foreach (int fps in new[] { 30, 50, 60, 100, 120, 144, 165, 244, 280 })
            {
                var rate = FlatJob(fps); var sim = new StaticPlatformSimulation(rate); var timing = new FrameTiming(fps);
                long ticks = 0;
                for (int i = 0; i < fps; i++) { ticks += timing.Advance(1); sim.Step(default, SearchAbilities.None, out _); }
                Check(sim.State.Pus == ticks && Math.Abs(sim.State.Phase - timing.Phase) < 2e-6, "Separate frame and PU clocks at " + fps);
            }
            var jump = FlatJob(); jump.Parameters.JumpForce = 250; jump.Options.Abilities = SearchAbilities.Jump;
            var jumping = new StaticPlatformSimulation(jump);
            jumping.Step(new FrameInput { Held = Buttons.Jump }, SearchAbilities.Jump, out _);
            Check(jumping.State.Player.Position.Y == 1, "Dynamic jump input follows first frame's physics");
            jumping.Step(new FrameInput { Held = Buttons.Jump }, SearchAbilities.Jump, out _);
            Check(jumping.State.Player.Position.Y > 1, "Jump buffered on one frame affects a later PU");
            var noUpgrade = FlatJob(); noUpgrade.Options.Abilities = SearchAbilities.Dash;
            var dash = new StaticPlatformSimulation(noUpgrade);
            dash.Step(new FrameInput { Held = Buttons.Dash }, SearchAbilities.Dash, out _); dash.Step(default, SearchAbilities.Dash, out _);
            Check(!dash.State.Player.Dashing, "Ability selection never grants a missing dash upgrade");
            SearchFiles.Write(Path.Combine(path, "job.json"), job);
            var imported = SearchFiles.Read<SearchJob>(Path.Combine(path, "job.json")); imported.Validate();
            Check(imported.Fps == job.Fps && imported.Geometry.Length == 1, "Worker job roundtrips without Unity references");
            string jobPath=Path.Combine(path,"job.json"), bytes=File.ReadAllText(jobPath);
            Check(bytes==Newtonsoft.Json.JsonConvert.SerializeObject(job,SearchFiles.Settings),"Streaming export preserves exact protocol bytes and hashes.");
            long size=new FileInfo(jobPath).Length;
            Reject(()=>SearchFiles.Read<SearchJob>(jobPath,size-1),"Bounded streaming import rejects an oversized file");
            Check(SearchFiles.Read<SearchJob>(jobPath,size).Fps==job.Fps,"The exact byte limit is accepted.");
            File.AppendAllText(jobPath," {}");
            Reject(()=>SearchFiles.Read<SearchJob>(jobPath),"Streaming import still rejects trailing JSON documents");
            File.WriteAllText(jobPath,bytes);
            var loop=new object[1];loop[0]=loop;
            Reject(()=>SearchFiles.Write(jobPath,loop),"Serialization errors abort atomic streaming export");
            Check(File.ReadAllText(jobPath)==bytes && !Directory.EnumerateFiles(path,"*.tmp").Any(),"Failed streaming export preserves the old file and removes the temporary file.");
            var progress=new SearchResult {BestFrames=2,Inputs=new[]{new FrameInput{X=1}},Path=new[]{new MotionVector(1,2)}};
            string progressPath=Path.Combine(path,"progress.json");SearchFiles.WriteProgress(progressPath,progress);
            var compact=SearchFiles.Read<SearchResult>(progressPath);
            Check(compact.BestFrames==2 && compact.Inputs.Length==0 && compact.Path.Length==0,"Live progress retains metrics without repeatedly serializing the candidate.");
            Check(progress.Inputs.Length==1 && progress.Path.Length==1,"Compact progress never mutates the solver's candidate.");
            var later = progress.Copy();
            later.Evaluated = 7477459;
            later.ActiveCheckpoint = 8;
            if (OperatingSystem.IsWindows())
            {
                // This reader allows other readers, but blocks ReplaceFile on Windows.
                using (File.Open(progressPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    SearchFiles.WriteProgress(progressPath, later);
                    Check(SearchFiles.Read<SearchResult>(progressPath).Evaluated == 0,
                        "A busy progress file keeps its last complete snapshot without aborting the solver.");
                    SearchFiles.WriteResult(Path.Combine(path, "result.json"), new SearchResult { Finished = true, Evaluated = later.Evaluated });
                    Check(SearchFiles.Read<SearchResult>(Path.Combine(path, "result.json")).Evaluated == later.Evaluated,
                        "A locked progress report cannot block the independent final result.");
                }
                using (File.Open(progressPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    Check(!SearchFiles.TryReadProgress(progressPath, out _), "Exclusive access skips live polling.");
                    Reject(() => SearchFiles.Write(progressPath, later), "Required writes still report locks");
                }
                string final = Path.Combine(path, "result.json");
                using var hold = File.Open(final, FileMode.Open, FileAccess.Read, FileShare.Read);
                var release = new System.Threading.Thread(() => { System.Threading.Thread.Sleep(80); hold.Dispose(); });
                release.Start();
                try { SearchFiles.WriteResult(final, new SearchResult { Finished = true, BestFrames = 77 }); }
                finally { release.Join(); }
                Check(SearchFiles.Read<SearchResult>(final).BestFrames == 77, "Publish the final result when a short lock clears.");
            }
            Check(!Directory.EnumerateFiles(path,"*.tmp").Any(), "Blocked replacements leave no staging files behind.");
            File.WriteAllText(progressPath + ".tmp", "another writer");
            SearchFiles.WriteProgress(progressPath, later);
            Check(SearchFiles.TryReadProgress(progressPath, out var resumed) && resumed.ActiveCheckpoint == 8 &&
                resumed.Evaluated == later.Evaluated, "The next live report catches up after a skipped publication.");
            Check(File.ReadAllText(progressPath + ".tmp") == "another writer", "Never delete a different publisher's staging file.");
            File.Delete(progressPath + ".tmp");
            progress.Finished=true;SearchFiles.WriteProgress(progressPath,progress);
            Check(SearchFiles.Read<SearchResult>(progressPath).Inputs.Length==1,"Finished progress retains a complete fallback candidate.");
            Check(SearchFiles.TryReadProgress(progressPath,out var live) && live.Finished,"A complete progress report is readable.");
            File.WriteAllText(progressPath,"{unfinished");
            Check(!SearchFiles.TryReadProgress(progressPath,out _),"A temporarily unreadable progress report does not cancel live search.");
            Reject(()=>SearchFiles.Read<SearchResult>(progressPath),"Final result parsing remains strict.");
            File.Delete(progressPath);
            Check(!SearchFiles.TryReadProgress(progressPath,out _),"A progress replacement race retains the previous metrics.");
            var movie = new Movie { BootstrapVersion = 4, Frames = Enumerable.Range(0, 5).Select(i => new MovieFrame { Input = new FrameInput { X = i / 5f } }).ToList() };
            string prefix = SearchFiles.PrefixHash(movie, 2); movie.Frames[4].Input.X = -1;
            Check(prefix == SearchFiles.PrefixHash(movie, 2), "Suffix edits do not change prefix fingerprint");
            movie.Frames[0].Input.X = -.5f;
            Check(prefix != SearchFiles.PrefixHash(movie, 2), "Executed-prefix edits invalidate search snapshot fingerprint");
            Console.WriteLine("PASS: " + count + " external search, simulation boundaries, snapshots, parallelism, and cancellation checks (experimental static model).");
        }
        finally { if (Directory.Exists(path)) Directory.Delete(path, true); }
    }
    private static void DoubleWallclipChecks(Action<bool,string> check, Action<FrameInput[][],FrameInput[][],string> mirror)
    {
        // Double Wall, 144 FPS. Frame 153 turns left, PU 154 changes facing,
        // 156 steers away, 157 jumps. Then 190 turns back, 193 presses Jump,
        // and the PU on frame 194 consumes the second press.
        const double phase = .012083333333333248;
        FrameInput[][] Trials(int side, int fps, double start, int limit = 180, float scale = 1, float rise = 0) =>
            WallclipInputs.Climb(side, 1, false, fps, start, scale, 50, 805, 27, limit,
                WallclipInputs.ClimbEntry.Aligned, rise).ToArray();
        bool Reference(FrameInput[] rows, int first)
        {
            if (rows.Length < 195 - first) return false;
            for (int f = first; f <= 194; f++)
            {
                var row = rows[f - first];
                int x = f < 156 || f >= 190 ? -1 : f == 156 ? 1 : 0;
                bool jump = f >= 154 && f < 190 || f >= 193;
                if (row.X != x || row.Y != 1 || row.Held != (jump ? Buttons.Jump : Buttons.None) || row.ExactEdges) return false;
            }
            return true;
        }
        var left = Trials(-1,144,phase);
        check(left.Any(rows => Reference(rows,153)), "The linked trial reproduces both observed presses and the one-frame turn-out.");
        check(Trials(-1,144,phase,42).Any(rows => Reference(rows,153)) &&
            Trials(-1,144,phase,41).All(rows => rows.Length <= 41 && !Reference(rows,153)),
            "The horizon must include the PU consuming the second press.");
        check(WallclipInputs.Climb(-1,1,true,144,.0059722222222222,1,29,805,27,90,
            WallclipInputs.ClimbEntry.JumpBuffered,0).Any(rows => Reference(rows,155)),
            "A first jump already buffered at a wall keeps its original press.");
        check(WallclipInputs.Climb(-1,1,true,144,.0068055555555555,1,805,805,27,80,
            WallclipInputs.ClimbEntry.Aligned,0).Any(rows => Reference(rows,158)),
            "A checkpoint after the jump PU can resume directly into neutral ascent.");
        check(WallclipInputs.Climb(-1,1,true,144,.0031944444444444,1,697,805,27,80,
            WallclipInputs.ClimbEntry.Aligned,0).Any(rows => Reference(rows,169)),
            "An intermediate checkpoint after the recent-jump timer expires can still try re-entry.");
        check(Trials(1,144,phase,2).Length==0 && Trials(1,144,phase,100,0).Length==0 &&
            Trials(1,30,phase).Length==0, "Skip unavailable input slots and frozen or insufficient frame budgets.");
        var balanced=Trials(-1,144,phase,rise:372);
        foreach (int side in new[] { -1, 1 })
        {
            // At input 130 the player is still below the wall. The takeoffs
            // for this balanced approach are consumed on frames 157 and 203.
            var approach = WallclipInputs.Climb(side, 0, true, 144, .01236111111111, 1, 400, 805, 27, 190,
                WallclipInputs.ClimbEntry.Aligned, 414, approaching:true).Single();
            check(approach.Take(20).All(row => row.X == 0 && row.Down(Buttons.Jump)) &&
                approach[23].X == side && approach[24].Down(Buttons.Jump) && approach[26].X == -side &&
                approach[69].X == side && !approach[69].Down(Buttons.Jump) && approach[72].Down(Buttons.Jump),
                "The overhead approach accounts for existing lift and preserves the one-input turn-out in either direction.");
            check(!WallclipInputs.Climb(side, 0, true, 144, .01236111111111, 1, 400, 805, 27, 70,
                WallclipInputs.ClimbEntry.Aligned, 414, approaching:true).Any(),
                "No extra trial if the approach has too few frames for the second jump.");
        }
        check(balanced.Length==left.Length+1 && balanced[0].Last().X==0 && balanced[0].Last().Down(Buttons.Jump) &&
            left.All(rows=>balanced.Any(variant=>variant.SequenceEqual(rows))),
            "A high goal adds a sustained, height-balanced ascent without removing the other trials.");
        foreach (int fps in new[]{50,60,100,120,144,165,244,280})
        {
            var clock=new FrameTiming(fps);
            var right=Trials(1,fps,clock.Phase);
            mirror(right,Trials(-1,fps,clock.Phase),$"Linked clips mirror at {fps} FPS.");
            var timings=new System.Collections.Generic.HashSet<int>();
            foreach(var rows in right)
            {
                var schedule=new FrameTiming(fps);
                var fixedInputs=new System.Collections.Generic.List<FrameInput>();
                FrameInput previous=default;
                foreach(var row in rows)
                {
                    if (schedule.Advance(1)>0) fixedInputs.Add(previous);
                    previous=row;
                }
                int turn=fixedInputs.FindIndex(row=>row.X==1);
                int back=fixedInputs.FindIndex(turn+2,row=>row.X==1);
                check(turn>=0 && back>turn+2 && !fixedInputs[turn].Down(Buttons.Jump) &&
                    fixedInputs[turn+1].X==-1 && fixedInputs[turn+1].Down(Buttons.Jump) &&
                    fixedInputs.Skip(turn+2).Take(back-turn-2).All(row=>row.X==0 && row.Down(Buttons.Jump)) &&
                    !fixedInputs[back].Down(Buttons.Jump) && fixedInputs[back+1].Down(Buttons.Jump) &&
                    rows.All(row=>!row.ExactEdges && row.Press==0 && row.Release==0 && (row.Held & ~Buttons.Jump)==0),
                    $"A {fps} FPS linked trial has a one-PU exit, neutral rise and a real second press.");
                timings.Add(back-turn-1);
            }
            check(timings.SetEquals(new[]{9,12,22}),$"The early, observed and late return timings stay aligned to PUs at {fps} FPS.");
        }
    }
}
