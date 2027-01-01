using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal static class CheckpointBudgetTests
{
    private sealed class Sim : IBranchSearchSimulation
    {
        private sealed class Branch{internal Sim Owner;internal SearchState State;}
        private readonly bool _inertia;
        public SearchState State{get;private set;}
        public SearchCacheStatistics CacheStatistics=>default;
        internal Sim(SearchJob job,bool inertia=false){_inertia=inertia;Restore(job.Start);}
        public void Restore(SearchState state)=>State=state.Copy();
        public object CaptureBranch()=>new Branch{Owner=this,State=State.Copy()};
        public void RestoreBranch(object value){var branch=(Branch)value;if(!ReferenceEquals(branch.Owner,this))throw new Exception("Cross-world token.");Restore(branch.State);}
        public bool Step(FrameInput input,SearchAbilities abilities,out string reason)
        {
            reason=null;var p=State.Player;p.Velocity.X=_inertia?p.Velocity.X+input.X*.2f:input.X;
            if (input.Y == 1) p.AirDashes = 1;
            p.Position.X+=p.Velocity.X;State.Previous=input;State.Time+=.02;State.Pus++;State.BackendState=(State.BackendState is int old?old:0)+1;
            State.WallJumps=(int)State.BackendState;return true;
        }
    }
    public static void Run()
    {
        int checks=0;void Check(bool value,string why){if(!value)throw new Exception(why);checks++;}
        void Reject(Action action,string why){try{action();}catch{checks++;return;}throw new Exception("Expected rejection: "+why);}
        double now = 0;
        var noOpportunity = new WallclipTimeBudget(() => now, 10, 2);
        now = 10;
        Check(noOpportunity.Expired() && noOpportunity.AddedSeconds == 0, "A search without a useful wall stops at the original deadline.");
        noOpportunity.Consider(0);
        Check(noOpportunity.Expired(), "A late worker cannot reopen a search after the deadline.");
        var stale = new WallclipTimeBudget(() => now, 10, 2);
        stale.Consider(0);
        stale.Reached(1);
        Check(stale.Expired() && stale.AddedSeconds == 0, "A wallclip for a checkpoint already reached cannot buy extra time.");
        var complete = new WallclipTimeBudget(() => now, 10, 2);
        complete.Consider(1);
        complete.Reached(2);
        Check(complete.Expired() && complete.AddedSeconds == 0, "A complete route needs no wallclip extension.");
        var current = new WallclipTimeBudget(() => now, 10, 2);
        current.Reached(1);
        current.Consider(1);
        System.Threading.Tasks.Parallel.For(0, 16, _ =>
        {
            if (current.Expired()) throw new Exception("A promising wallclip should grant extra time to every worker.");
        });
        Check(current.AddedSeconds == 5, "Concurrent workers share one wallclip extension.");
        now = 14.99;
        Check(!current.Expired(), "The first extension remains open until the adjusted deadline.");
        now = 15;
        current.Consider(1);
        Check(current.Expired() && current.AddedSeconds == 5, "Further wallclip attempts cannot extend the budget again.");
        var timingOptions = new SearchOptions { ExtraWallclipTime = true };
        Check(!timingOptions.UseWallclipTime && !Newtonsoft.Json.JsonConvert.SerializeObject(timingOptions).Contains("ExtraWallclipTime"),
            "The extra search time is inactive and omitted from a job with wallclips disabled.");
        timingOptions.GlitchPolicy = SearchOptions.WallclipPolicy;
        Check(Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(timingOptions)).UseWallclipTime,
            "An enabled wallclip extension survives job serialization.");
        var job=SearchTests.FlatJob();job.Options.Horizon=5;job.Options.Seconds=1;job.Options.Workers=1;
        AutomaticFrames(Check);
        Check(job.Options.FrameAllowance==1000&&!job.Options.UseFrameTarget,"Frame allowance defaults to 1000 and the hard maximum remains the default mode.");
        var bounded=new SectionSearch().Run(job,()=>false,null);
        Check(bounded.Inputs.Length==0,"The original maximum still forbids a route beyond its frame limit.");
        job.Options.UseFrameTarget=true;job.Options.FrameAllowance=20;
        var beyond=new SectionSearch().Run(job,()=>false,null);
        Check(beyond.Inputs.Length>5&&beyond.Inputs.Length<=25,"Frame target mode permits a route beyond the target within the configured allowance.");
        job.Options.FrameAllowance=20000;Reject(job.Validate,"Combined frame limit is bounded.");
        job.Options.FrameAllowance=20;job.Options.UseCheckpointLookahead=true;Reject(job.Validate,"Lookahead cannot be enabled without per-checkpoint budgets.");
        job.Options.UseCheckpointLookahead=false;

        var forecast=new CheckpointSearchObjective{Next=new SearchCheckpoint{X=12,Y=1,Radius=1},LookaheadFrames=3,RemainingFrames=20,PixelsPerFrame=1,Stop=()=>false};
        var moving=SearchTests.FlatJob();moving.Start.Player.Position=new MotionVector(0,1);moving.Start.Player.Velocity.X=2;moving.Start.BackendState=17;
        var good=new Sim(moving,true);string before=SearchFiles.Hash(good.State);object hidden=good.State.BackendState;
        var goodScore=forecast.Evaluate(good,4,SearchAbilities.None);
        Check(goodScore.Frames>0&&goodScore.Pus==goodScore.Frames,"Lookahead performs and counts actual future simulation frames/PUs.");
        Check(SearchFiles.Hash(good.State)==before&&Equals(hidden,good.State.BackendState),"Lookahead restores position, velocity, clocks, input and hidden-world state.");
        moving.Start.Player.Velocity.X=-2;var bad=new Sim(moving,true);var badScore=forecast.Evaluate(bad,4,SearchAbilities.None);
        Check(goodScore.Score<badScore.Score&&goodScore.Distance<badScore.Distance,"A checkpoint arrival moving toward the next point ranks above one moving away.");

        SearchResult Segment(SearchJob stage,Func<bool> stop,Action<SearchResult> publish,Func<SearchJob,ISearchSimulation> create)
        {
            var sim=create(stage);var route=new CheckpointRoute(stage.Options);var rows=new List<FrameInput>();
            while(rows.Count<stage.Options.FrameLimit&&Math.Abs(sim.State.Player.Position.X-stage.Options.GoalX)>stage.Options.GoalRadius)
            {var row=new FrameInput{X=Math.Sign(stage.Options.GoalX-sim.State.Player.Position.X)};sim.Step(row,stage.Options.Abilities,out _);rows.Add(row);}
            bool reached=Math.Abs(sim.State.Player.Position.X-stage.Options.GoalX)<=stage.Options.GoalRadius;
            var result=new SearchResult{Inputs=reached?rows.ToArray():Array.Empty<FrameInput>(),BestFrames=reached?rows.Count:-1,BestScore=reached?rows.Count:double.MaxValue,Depth=rows.Count,Finished=true};
            publish(result.Copy());while(!stop())Thread.Sleep(2);return result;
        }
        var sequential=SearchTests.FlatJob();sequential.Options.SecondsPerCheckpoint=true;sequential.Options.Seconds=1;sequential.Options.Horizon=20;
        sequential.Options.Checkpoints=new[]{new SearchCheckpoint{X=3,Y=1,Radius=1},new SearchCheckpoint{X=7,Y=1,Radius=1}};
        var reports=new List<SearchResult>();var seenStarts=new List<SearchState>();
        SearchResult ObserveSegment(SearchJob stage,Func<bool> stop,Action<SearchResult> publish,Func<SearchJob,ISearchSimulation> create)
        {seenStarts.Add(stage.Start.Copy());return Segment(stage,stop,publish,create);}
        var watch=Stopwatch.StartNew();var resultRoute=CheckpointSearch.Run(sequential,()=>false,r=>reports.Add(r.Copy()),j=>new Sim(j),ObserveSegment);
        Check(resultRoute.Inputs.Length==6&&resultRoute.CheckpointsReached==2,"Sequential search joins reached checkpoint segments into one complete route.");
        Check(watch.Elapsed.TotalSeconds>=1.8&&reports.Any(r=>r.ActiveCheckpoint==1)&&reports.Any(r=>r.ActiveCheckpoint==2&&r.StageSeconds<.5),"Each checkpoint receives a fresh one-second clock.");
        Check(seenStarts.Count==2&&seenStarts[1].Player.Position.X==2&&seenStarts[1].Player.Velocity.X==1&&Equals(seenStarts[1].BackendState,2)&&seenStarts[1].Pus==2,"Checkpoint handoff retains full dynamic state and hidden history rather than resetting or teleporting the player.");
        Check(resultRoute.Path.Length==resultRoute.Inputs.Length+1&&resultRoute.CommittedFrames==6,"Only selected segment inputs are committed; path/frame counts remain aligned.");
        sequential.Options.Horizon=5;var failure=CheckpointSearch.Run(sequential,()=>false,null,j=>new Sim(j),Segment);
        Check(failure.Inputs.Length==0&&failure.CheckpointsReached==1&&failure.Status.Contains("not reached"),"The frame cap applies to the whole section; an incomplete route is not an acceptable candidate.");
        var cancelled=CheckpointSearch.Run(sequential,()=>true,null,j=>new Sim(j),Segment);
        Check(cancelled.Status=="Cancelled"&&cancelled.Inputs.Length==0,"Cancelling a staged search never exposes a partial route as a complete candidate.");
        sequential.Options.Horizon=20;bool stopAfterFirst=false;
        var partial=CheckpointSearch.Run(sequential,()=>stopAfterFirst,r=>{if(r.ActiveCheckpoint==2&&r.CommittedFrames>0)stopAfterFirst=true;},j=>new Sim(j),Segment);
        Check(partial.Status=="Cancelled"&&partial.CheckpointsReached==1&&partial.CommittedFrames>0&&partial.Inputs.Length==0,"Cancellation after a committed checkpoint still withholds the incomplete route.");
        var improvement = sequential.CopyForSearch();
        improvement.ImproveRoute = true;
        var advance = Enumerable.Repeat(new FrameInput { X = 1 }, 6).ToArray();
        improvement.SeedInputs = new FrameInput[2].Concat(advance).ToArray();
        SearchResult FinishWith(FrameInput[] inputs)
        {
            var report = CheckpointSearch.Run(improvement, () => false, null, j => new Sim(j), (j, _, _, _) => {
                Check(j.Options.Checkpoints.Length == 2, "Improve Run compares completion across every checkpoint in one pass");
                return new SearchResult { Inputs = inputs, BestFrames = inputs.Length, Finished = true };
            });
            return report;
        }
        var faster = FinishWith(advance);
        Check(faster.ImprovementBaselineFrames == 8 && faster.BestFrames == 6 && faster.Verification == "Unverified" &&
            faster.Routes.Any(r => r.SelectedSeed && r.Inputs.SequenceEqual(improvement.SeedInputs)),
            "A shorter candidate has a comparable baseline and preserves the original selected run");
        var slower = FinishWith(new FrameInput[4].Concat(advance).ToArray());
        Check(slower.Status == "Selected route retained" && slower.Inputs.SequenceEqual(improvement.SeedInputs),
            "A slower complete result cannot displace the selected route");
        sequential.Options.Horizon=3;sequential.Options.UseFrameTarget=true;sequential.Options.FrameAllowance=12;
        sequential.Options.UseCheckpointLookahead=true;sequential.Options.CheckpointLookaheadFrames=3;sequential.Options.Workers=2;
        var beam=CheckpointSearch.Run(sequential,()=>false,null,j=>new Sim(j),(j,c,p,f)=>new SectionSearch().Run(j,c,p,f));
        Check(beam.Inputs.Length>=6&&beam.Inputs.Length<=15&&beam.CheckpointsReached==2&&beam.LookaheadSimulatedFrames>0,"Real Beam search uses lookahead and per-checkpoint budgets within the target plus allowance.");
        sequential.Options.Mode="chain";sequential.Options.Chain="R:1-15";
        var chain=CheckpointSearch.Run(sequential,()=>false,null,j=>new Sim(j),(j,c,p,f)=>new ChainSearch().Run(j,c,p,f));
        Check(chain.Inputs.Length>=6&&chain.CheckpointsReached==2&&chain.LookaheadSimulatedFrames>0,"Chain duration ranges shrink to the remaining global allowance across checkpoint stages.");
        Check(SearchFiles.Hash(sequential.Options)==SearchFiles.Hash(Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(sequential.Options))),"Search options preserve target, allowance, checkpoint time and lookahead settings through serialization.");
        var choices = SearchTests.FlatJob();
        choices.Options.SecondsPerCheckpoint = true; choices.Options.Seconds = 1; choices.Options.CheckpointArrivals = 2;
        choices.Options.Checkpoints = new[] { new SearchCheckpoint { X = 3, Y = 1, Radius = 1 }, new SearchCheckpoint { X = 7, Y = 1, Radius = 1 } };
        var forward = new FrameInput { X = 1 };
        var refill = new FrameInput { Y = 1 };
        SearchResult Choose(SearchJob stage, Func<bool> stop, Action<SearchResult> publish, Func<SearchJob, ISearchSimulation> create)
        {
            if (stage.Options.GoalX == 3)
            {
                var alternate = create(stage);
                var rows = new[] { refill, forward, forward };
                foreach (var row in rows) alternate.Step(row, stage.Options.Abilities, out _);
                stage.Routes.Offer(1, 0, rows.Length, rows.Length, SearchRoutes.ArrivalKey.From(alternate.State), () => rows);
                return new SearchResult { Inputs = new[] { forward, forward }, BestFrames = 2 };
            }
            return stage.Start.Player.AirDashes == 0 ? new SearchResult() :
                new SearchResult { Inputs = Enumerable.Repeat(forward, 4).ToArray(), BestFrames = 4 };
        }
        var combined = CheckpointSearch.Run(choices, () => false, null, j => new Sim(j), Choose);
        Check(combined.Inputs.Length == 7 && combined.Inputs[0].Y == 1 && combined.CheckpointsReached == 2,
            "The slower arrival survives the first checkpoint and keeps its resource for the next leg.");
        Check(combined.Routes.Length > 1 && combined.Routes[0].Winner &&
            combined.Routes[1].Checkpoints == 1 && combined.Routes[1].Distance > 0,
            "The ranked map list includes the winning route first and a partial route.");
        choices.Options.CheckpointArrivals = 1;
        Check(CheckpointSearch.Run(choices, () => false, null, j => new Sim(j), Choose).Inputs.Length == 0,
            "The creator's single-arrival limit discards the slower arrival.");

        var mapJob = SearchTests.FlatJob(); mapJob.Options.GoalX = 120; mapJob.Options.GoalRadius = 1;
        mapJob.Geometry = new[] { new SearchBody { MinX = 48, MaxX = 72, MinY = -112, MaxY = 112 } };
        var mapGuide = GeometryGuide.Create(mapJob, new CheckpointRoute(mapJob.Options));
        Check(mapGuide.ExtraDistance(mapJob.Start.Player.Position, 0, 119) > 40,
            "The guide reflects the detour around a tall solid wall.");
        Check(mapGuide.ExtraDistance(new MotionVector(-1000, 0), 0, 1120) == 0,
            "A position outside captured guidance falls back to the direct distance.");

        var approach = WallclipInputs.Approach(1, true, -1, true, 144, .012, 1, 2, 5, 40).ToArray();
        Check(approach.Length >= 2 && approach.All(r => r[0].X == 1 && r[0].Down(Buttons.Jump) &&
            r.Any(i => i.X == -1 && !i.Down(Buttons.Jump)) && r.Last().Down(Buttons.Jump)),
            "Longer wallclip trials keep the jump held on approach and release and re-press at the turn.");
        Console.WriteLine("Checkpoint budget and lookahead checks passed: "+checks);
    }

    private static void AutomaticFrames(Action<bool, string> check)
    {
        var job = SearchTests.FlatJob();
        var options = job.Options;
        check(!options.UseAutomaticFrames && !Newtonsoft.Json.JsonConvert.SerializeObject(options).Contains("AutomaticFrames"),
            "Jobs without automatic budgeting keep the old serialized form.");
        options.AutomaticFrames = true;
        options.Horizon = 3;
        options.GoalX = 120;
        options.Seconds = 1;
        options.Workers = 1;
        AdaptiveFrameBudget Budget()
        {
            var route = new CheckpointRoute(options);
            return AdaptiveFrameBudget.Create(job, route, GeometryGuide.Create(job, route));
        }
        var flat = Budget();
        check(flat.Estimate > 3 && flat.Limit > flat.Estimate && options.FrameLimit == 20000,
            "The live window is separate from both the old manual value and the safety ceiling.");
        var copy = Newtonsoft.Json.JsonConvert.DeserializeObject<SearchOptions>(Newtonsoft.Json.JsonConvert.SerializeObject(options));
        check(copy.UseAutomaticFrames && SearchFiles.Hash(options) == SearchFiles.Hash(copy), "Automatic mode survives a worker round trip.");
        job.Fps = 280;
        check(Math.Abs(Budget().Estimate - flat.Estimate * 280.0 / 50) < 6, "Travel estimates follow TAS FPS.");
        job.Fps = 50;
        job.Geometry = new[] { new SearchBody { MinX = 48, MaxX = 72, MinY = -112, MaxY = 112 } };
        check(Budget().Estimate > flat.Estimate, "Geometry adds travel time for a detour.");
        job.Geometry = Array.Empty<SearchBody>();
        job.Start.Player.Momentum.X = 600;
        check(Budget().Estimate < flat.Estimate, "Forward momentum reduces the estimate.");
        job.Start.Player.Momentum.X = 0;
        options.GoalY = 121; options.GoalX = 0;
        check(Budget().Estimate > flat.Estimate, "An ascent has a higher estimate than a flat run of the same length.");
        options.GoalY = 1; options.GoalX = 120;
        job.Start.Player.AirDashes = 1;
        options.Abilities = SearchAbilities.Dash;
        check(Budget().Estimate < flat.Estimate, "An allowed available dash can reduce the estimate.");
        job.StartingUnlocks = new SearchUnlocks { Abilities = SearchAbilities.Jump };
        check(Budget().Estimate == flat.Estimate, "An explicitly locked dash gives no starting speed credit.");
        job.StartingUnlocks = null;
        options.Abilities = SearchAbilities.None;
        check(Budget().Estimate == flat.Estimate, "Disallowed dash does not reduce the estimate.");
        int initial = flat.Limit;
        System.Threading.Tasks.Parallel.For(0, 32, _ => flat.Observe(initial, 0, 15));
        check(flat.Limit == initial + initial / 2, "Concurrent workers share a single expansion at the same boundary.");
        int grown = flat.Limit;
        for (int i = 0; i < 520; i++) flat.Observe(10, 0, 50);
        check(flat.Stalled && flat.Limit == grown, "Stalled attempts increase diversity without buying frames.");
        flat.Observe(grown, 0, 95);
        check(flat.Limit > grown, "A detour can expand at the boundary even when temporarily farther away.");
        flat.Observe(grown, 0, 10);
        check(!flat.Stalled, "Closer arrivals restore normal exploration.");
        flat.Found(85); flat.Found(90); flat.Observe(grown, 0, 1);
        check(flat.Limit == 85, "A slower finish cannot reopen a solved window.");
        job.Objective = new CheckpointSearchObjective { Next = new SearchCheckpoint(), LookaheadFrames = 5 };
        var stage = Budget(); stage.Found(23);
        check(stage.Limit > 23, "An intermediate point can keep later arrivals for lookahead.");
        job.Objective = null;
        options.StartFrame = Movie.MaxFrames - 12;
        check(Budget().Limit == 12 && options.FrameLimit == 12, "Automatic budgeting respects remaining movie capacity.");
        options.StartFrame = 0;
        var capped = Budget();
        for (int i = 0; i < 32; i++) capped.Observe(capped.Limit, 0, 100);
        check(capped.Limit == 20000, "Repeated expansion cannot exceed the section ceiling.");
        job.ImproveRoute = true;
        job.SeedInputs = new FrameInput[350];
        check(Budget().Limit >= 350, "The complete Improve Run seed fits in the initial window.");
        job.ImproveRoute = false; job.SeedInputs = Array.Empty<FrameInput>();
        options.Mode = "chain";
        check(Budget() == null && options.FrameLimit == 3, "Exhaustive chains keep their explicit limit.");
        options.Mode = "beam";
        job.Parameters.RunSpeed = 100;
        options.GoalX = 65;
        string before = SearchFiles.Hash(options);
        var solution = new SectionSearch().Run(job, () => false, null, j => new Sim(j));
        check(solution.FrameExpansions > 0 && solution.Inputs.Length == 64 && solution.ActiveFrameLimit == 64,
            "Beam grows beyond a short estimate and tightens to the best valid route.");
        check(SearchFiles.Hash(options) == before && solution.Seconds >= .9,
            "Growth preserves settings and the original search clock.");
        options.SecondsPerCheckpoint = true;
        options.Checkpoints = new[] { new SearchCheckpoint { X = 42, Y = 1, Radius = 1 }, new SearchCheckpoint { X = 99, Y = 1, Radius = 1 } };
        var ceilings = new List<int>();
        var result = CheckpointSearch.Run(job, () => false, null, j => new Sim(j), (j, c, p, f) =>
        {
            ceilings.Add(j.Options.FrameLimit);
            return new SectionSearch().Run(j, c, p, f);
        });
        check(ceilings.SequenceEqual(new[] { 20000, 19959 }) && result.BestFrames == 98 && result.ActiveFrameLimit == 98,
            "Stages recalculate from the retained arrival and share one hard ceiling.");
        check(result.FrameExpansions >= 3 && result.Depth >= result.BestFrames && result.EstimatedFrames > 41,
            "Staged results include prefix frames and expansions from both stages.");
    }
}
