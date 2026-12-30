using System;
using System.IO;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.Core.Simulation;
using Newtonsoft.Json;

internal static class EngineSearchTests
{
    private sealed class Linear : ISearchSimulation
    {
        public SearchState State {get;private set;}
        public Linear(SearchJob job) => Restore(job.Start);
        public void Restore(SearchState state) => State=state.Copy();
        public bool Step(FrameInput input,SearchAbilities abilities,out string reason)
        { reason=null; State.Player.Position=new MotionVector(State.Player.Position.X+input.X,State.Player.Position.Y); State.Pus++; return true; }
    }
    public static void Run()
    {
        int checks=0;
        void Check(bool value,string why) { if(!value) throw new Exception(why); checks++; }
        void Reject(Action action,string why) { try {action();} catch(InvalidDataException) {checks++;return;} catch(NotSupportedException) {checks++;return;} throw new Exception(why); }
        string hash=Convert.ToBase64String(new byte[32]);
        SearchJob Job() => new SearchJob { Fps=280, Simulator=EngineSearchSpec.Backend, HalfWidth=1,HalfHeight=1,
            Engine=new EngineSearchSpec {TraceHash=hash,StartHash=hash,WorldHash=hash,AnimationHash=hash},
            Options=new SearchOptions {StartFrame=0,GoalSet=true,GoalX=3,GoalY=0,GoalRadius=1,Horizon=3,Seconds=2,Workers=2,
                Abilities=SearchAbilities.None,Mode="chain",Chain="R:1-3"} };
        var job=Job(); job.Validate(); Check(job.Fps==280,"Game-code jobs retain the selected recording FPS.");
        job.Options.ExperimentalWorkStealing=true;
        Check(job.Options.Copy().ExperimentalWorkStealing,"Experimental scheduling survives detached option copies.");
        var threaded=JsonConvert.DeserializeObject<SearchJob>(JsonConvert.SerializeObject(job,SearchFiles.Settings),SearchFiles.Settings);
        Check(threaded.Options.ExperimentalWorkStealing,"Experimental scheduling survives the worker protocol.");
        var archive=Job();archive.Options.Mode="wave";archive.Validate();Check(archive.Options.Mode=="wave","Wave search is a distinct selectable mode.");
        Reject(()=>new SectionSearch().Run(archive,()=>false,null,j=>new Linear(j)),"Archive search must not silently execute beam search.");
        archive.Simulator=SearchJob.Backend;archive.Engine=null;Reject(archive.Validate,"The archive mode needs the verified frame backend.");
        var metrics=JsonConvert.DeserializeObject<SearchResult>(JsonConvert.SerializeObject(new SearchResult{Algorithm="wave",ArchiveCells=12,Splices=3,PlateauDrifts=2,StateHits=44,StateReplays=5},SearchFiles.Settings),SearchFiles.Settings);
        Check(metrics.Algorithm=="wave" && metrics.ArchiveCells==12 && metrics.Splices==3 && metrics.StateHits==44,"Wave search progress metrics survive the worker protocol.");
        var restored=JsonConvert.DeserializeObject<SearchJob>(JsonConvert.SerializeObject(job,SearchFiles.Settings),SearchFiles.Settings);
        restored.Validate(); Check(restored.Engine.TraceHash==hash && restored.Simulator==EngineSearchSpec.Backend,"Engine identities survive a type-free JSON round trip.");
        var paused=Job();
        paused.Options.StartFrame=502;
        paused.GameHash="game";
        paused.Start.Phase=.005;
        paused.Start.Previous=new FrameInput { X=1, Held=Buttons.Jump, Press=Buttons.Jump, ExactEdges=true };
        var capture=new SimulationTrace {
            Fps=paused.Fps,GameHash=paused.GameHash,WorldHash=hash,AdvanceMode="before-pacing",
            StartFrame=502,StartPhase=paused.Start.Phase,Previous=paused.Start.Previous,
            CaptureSprings=true,CaptureOrbs=true,CaptureMovers=true,
            Samples={new SimulationSample { Phase="start" }}
        };
        capture.Validate();
        Check(EngineSearchSpec.ValidateStart(paused,capture),"The paused frame needs only one native sample and no earlier inputs.");
        var wire=JsonConvert.DeserializeObject<SimulationTrace>(JsonConvert.SerializeObject(capture,SearchFiles.Settings),SearchFiles.Settings);
        Check(EngineSearchSpec.ValidateStart(paused,wire),"The worker sees the same PU phase and previous button edges.");
        wire.Previous.Press=Buttons.None;
        Reject(()=>EngineSearchSpec.ValidateStart(paused,wire),"Do not lose a previous button edge.");
        wire.Previous=capture.Previous;
        wire.StartPhase=0;
        Reject(()=>EngineSearchSpec.ValidateStart(paused,wire),"Do not start on a different PU schedule.");
        wire.StartPhase=capture.StartPhase;
        wire.StartFrame--;
        Reject(()=>EngineSearchSpec.ValidateStart(paused,wire),"A snapshot from a different cursor cannot be reused.");
        wire.StartFrame=capture.StartFrame;
        wire.Fps=144;
        Reject(()=>EngineSearchSpec.ValidateStart(paused,wire),"A snapshot must match the recording FPS.");
        wire.Fps=capture.Fps;
        wire.Samples.Clear();
        Reject(()=>EngineSearchSpec.ValidateStart(paused,wire),"A snapshot still needs a native witness.");
        capture.Inputs.Add(new FrameInput());
        capture.Samples.Add(new SimulationSample { Frame=0 });
        Reject(()=>EngineSearchSpec.ValidateStart(paused,capture),"A paused snapshot cannot apply earlier inputs a second time.");
        capture.StartFrame=0;
        Reject(()=>EngineSearchSpec.ValidateStart(paused,capture),"Do not treat a truncated old job as a snapshot.");
        paused.Options.StartFrame=1;
        Check(!EngineSearchSpec.ValidateStart(paused,capture),"Complete legacy jobs still follow the prefix verification path.");
        var points = new CheckpointRoute(new SearchOptions { Checkpoints = new[] {
            new SearchCheckpoint { X=0, Radius=1 }, new SearchCheckpoint { X=-5, Radius=1 } } });
        var diagnostics=new VerificationDiagnostics(647,4,new MotionVector[5]);
        diagnostics.Observe(points,646,new MotionVector(0,0),true);
        diagnostics.Observe(points,647,new MotionVector(8,2),true);
        Check(diagnostics.CheckpointsReached==0,"Ignore checkpoints in the original prefix.");
        diagnostics.Observe(points,648,new MotionVector(.004f,0),true);
        Check(diagnostics.FirstDifferenceFrame==null,"Skip boundary synchronization and harmless coordinate rounding.");
        diagnostics.Observe(points,649,new MotionVector(-3.19f,0),true);
        diagnostics.Observe(points,650,new MotionVector(-5,0),false);
        diagnostics.Observe(points,651,new MotionVector(-5,0),true);
        Check(diagnostics.CheckpointsReached==1,"A death or respawn inside a checkpoint must not credit it.");
        Check(diagnostics.FirstDifferenceFrame==648 && diagnostics.Actual.Value.X==-3.19f && diagnostics.DeathFrame==649,
            "Report the first differing input row and the first death even if replay continues.");
        diagnostics=new VerificationDiagnostics(647,4,Array.Empty<MotionVector>());
        diagnostics.Observe(points,648,new MotionVector(4,5),false);
        Check(diagnostics.FirstDifferenceFrame==null && diagnostics.DeathFrame==647,"Death reporting also works without a predicted path.");
        diagnostics=new VerificationDiagnostics(647,4,new MotionVector[3]);
        diagnostics.Observe(points,647,new MotionVector(0,0),true);
        diagnostics.Observe(points,648,new MotionVector(-2,0),true);
        diagnostics.Observe(points,651,new MotionVector(-5,0),true);
        Check(diagnostics.CheckpointsReached==2 && !diagnostics.FirstDifferenceFrame.HasValue,
            "Count native start and final checkpoints without comparing downsampled map points as input frames.");
        var token=new object(); var state=new SearchState {BackendState=token};
        Check(ReferenceEquals(state.Copy().BackendState,token),"A detached node retains its backend's immutable input-history token.");
        Check(!JsonConvert.SerializeObject(state,SearchFiles.Settings).Contains("BackendState"),"Worker-only state must never be serialised into jobs or TAS files.");
        var bad=Job(); bad.Engine=null; Reject(bad.Validate,"Missing native file identities must fail.");
        bad=Job(); bad.Engine.WorldHash=Convert.ToBase64String(new byte[31]); Reject(bad.Validate,"Hashes must be SHA-256 length.");
        bad=Job(); bad.Engine.StartHash="../start.json"; Reject(bad.Validate,"Paths must not masquerade as file identities.");
        bad=Job(); bad.Simulator=SearchJob.Backend; Reject(bad.Validate,"Static jobs cannot carry an engine capture.");
        bad=Job(); bad.Simulator="unknown"; Reject(bad.Validate,"Unknown backends must fail.");
        Reject(() => new StaticPlatformSimulation(job),"Never run a game-code job in the approximate static model.");
        Reject(() => new ChainSearch().Run(job,()=>false,null),"A chain needs the explicit game-code factory.");
        Reject(() => new SectionSearch().Run(job,()=>false,null),"A beam needs the explicit game-code factory.");
        var chain=new ChainSearch().Run(job,()=>false,null,j=>new Linear(j));
        Check(chain.Simulator==EngineSearchSpec.Backend && chain.Inputs.Length>0 && chain.Verification=="Unverified","Pluggable chain results retain their backend and require native verification.");
        job.Options.Mode="beam";
        var beam=new SectionSearch().Run(job,()=>false,null,j=>new Linear(j));
        Check(beam.Simulator==EngineSearchSpec.Backend && beam.Inputs.Length>0 && beam.Verification=="Unverified","Pluggable beam results retain their backend and require native verification.");
        Console.WriteLine("Engine search contract checks passed: " + checks);
    }
}
