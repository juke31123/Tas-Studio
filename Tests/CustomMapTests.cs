using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.Core.Simulation;

internal static class CustomMapTests
{
    public static void Run()
    {
        int count=0;void Check(bool value,string why){if(!value)throw new Exception(why);count++;}
        void Reject(Action action,string why){try{action();}catch{count++;return;}throw new Exception("Expected rejection: "+why);}
        string root=Path.Combine(Path.GetTempPath(),"tas-custom-maps-"+Guid.NewGuid().ToString("N"));
        try
        {
            Check(CustomMapCatalog.List(root).Length==0,"A missing Navigator map folder has no custom choices.");
            Directory.CreateDirectory(Path.Combine(root,"second"));Directory.CreateDirectory(Path.Combine(root,"first"));Directory.CreateDirectory(Path.Combine(root,"unrelated"));
            File.WriteAllText(Path.Combine(root,"second","map.json"),"{\"groups\":[],\"name\":\"Zoo\",\"uid\":\"two\"}");
            File.WriteAllText(Path.Combine(root,"first","map.json"),"{\"formatVersion\":1,\"name\":\"Alpha\",\"groups\":[]}");
            var maps=CustomMapCatalog.List(root);
            Check(maps.Length==2&&maps[0].Id=="first"&&maps[1].Name=="Zoo","Map discovery reads names, sorts choices and ignores unrelated folders.");
            Directory.CreateDirectory(Path.Combine(root,"newly-installed"));File.WriteAllText(Path.Combine(root,"newly-installed","map.json"),"{\"name\":\"Added while running\",\"groups\":[]}");
            Check(CustomMapCatalog.List(root).Any(m=>m.Id=="newly-installed"),"A later scan discovers maps installed after the first scan without a fixed map list.");
            string hash=CustomMapCatalog.Fingerprint(root,"first");
            File.WriteAllText(Path.Combine(root,"first","hub.json"),"{\"title\":\"metadata only\"}");
            Check(CustomMapCatalog.Fingerprint(root,"first")==hash,"Hub metadata does not change the gameplay fingerprint.");
            File.WriteAllText(Path.Combine(root,"first","texture.png"),"native map asset");
            Check(CustomMapCatalog.Fingerprint(root,"first")!=hash,"Bundled map assets participate in replay identity.");
            Reject(()=>CustomMapCatalog.Fingerprint(root,"../first"),"Path traversal");Reject(()=>CustomMapCatalog.Fingerprint(root,"missing"),"Missing map");
            var setup=new TasStartSetup{CustomMapId="first",CustomMapName="Alpha",CustomMapHash=CustomMapCatalog.Fingerprint(root,"first"),VmanMode=2};setup.Validate();
            var clone=setup.Clone();Check(clone.IsCustomMap&&clone.CustomMapHash==setup.CustomMapHash&&clone.VmanMode==2,"Configured starts retain map and VMAN settings.");
            var alias = setup.Clone();
            alias.CustomMapId = "old-export";
            var resolved = CustomMapCatalog.ResolveForReplay(root, alias);
            Check(resolved.CustomMapId == "first" && resolved.CustomMapHash == alias.CustomMapHash &&
                alias.CustomMapId == "old-export", "Matching map content resolves a changed Navigator ID without rewriting the recording.");
            alias.CustomMapHash = new string('f', 64);
            resolved = CustomMapCatalog.ResolveForReplay(root, alias);
            Check(resolved.CustomMapId == "first" && resolved.CustomMapHash == setup.CustomMapHash &&
                alias.CustomMapHash != resolved.CustomMapHash, "A unique same-name revision can be verified while retaining the recorded hash.");
            File.WriteAllText(Path.Combine(root, "second", "map.json"), "{\"name\":\"Alpha\",\"groups\":[]}");
            Reject(() => CustomMapCatalog.ResolveForReplay(root, alias), "Two different map revisions share the recorded name");
            alias.CustomMapHash = setup.CustomMapHash;
            Check(CustomMapCatalog.ResolveForReplay(root, alias).CustomMapId == "first", "An exact revision resolves an ambiguous display name.");
            alias.CustomMapName = "Unavailable map"; alias.CustomMapHash = new string('f', 64);
            Reject(() => CustomMapCatalog.ResolveForReplay(root, alias), "No installed map matches the recording");
            setup.RequireLoadedMap("first",setup.CustomMapHash);count++;
            Reject(()=>setup.RequireLoadedMap("second",setup.CustomMapHash),"Capturing the wrong loaded map");
            Reject(()=>setup.RequireLoadedMap("first",new string('0',64)),"Capturing a different loaded map revision");
            Reject(()=>new TasStartSetup().RequireLoadedMap("first",setup.CustomMapHash),"Capturing a custom map for a base-game TAS");
            string path=Path.Combine(root,"start.json");SearchFiles.Write(path,setup);var loaded=SearchFiles.Read<TasStartSetup>(path);
            Check(SearchFiles.Hash(loaded)==SearchFiles.Hash(setup),"Map identity and VMAN settings survive file round trips.");
            var job=SearchTests.FlatJob();job.CustomMapId=setup.CustomMapId;job.CustomMapName=setup.CustomMapName;job.CustomMapHash=setup.CustomMapHash;job.Validate();
            SearchFiles.Write(Path.Combine(root,"job.json"),job);var loadedJob=SearchFiles.Read<SearchJob>(Path.Combine(root,"job.json"));
            Check(loadedJob.CustomMapId==setup.CustomMapId&&loadedJob.CustomMapHash==setup.CustomMapHash,"External search jobs preserve the captured map's identity.");
            job.CustomMapHash="invalid";Reject(job.Validate,"A search job missing its map fingerprint");
            setup.Course=1;Reject(setup.Validate,"Mixing a built-in course and custom map");setup.Course=0;
            setup.VmanMode=3;Reject(setup.Validate,"Unknown VMAN mode");setup.VmanMode=1;setup.VmanSeconds=0;Reject(setup.Validate,"Empty VMAN time limit");
            setup.VmanSeconds=120;setup.Validate();Check(setup.VmanSeconds==120,"Timed VMAN accepts an authored duration.");
            string Float(float value)=>SimulationTraceComparer.Float(value);
            Check(CustomMapPhysics.Matches("body/velocity/x",Float(0),Float(-.00006103515625f),true),"Measured custom-tile native velocity residuals can reconstruct a search prefix.");
            Check(!CustomMapPhysics.Matches("body/position/y",Float(0),Float(.001f),true),"Meaningful position drift still rejects a custom-map search prefix.");
            Check(!CustomMapPhysics.Matches("body/velocity/x",Float(0),Float(.000001f),false),"Built-in map prefix checks remain bit exact.");
            Check(!CustomMapPhysics.Matches("player/momentum/x",Float(0),Float(.000001f),true)&&!CustomMapPhysics.Matches("vman/time","0","1",true),"Movement state and clocks never use custom-map body tolerances.");
            Check(!CustomMapPhysics.Matches("body/velocity/x",Float(0),Float(float.NaN),true),"Non-finite custom-map physics residuals are rejected.");
            Check(CustomMapPhysics.Matches("physics-box/-123/velocity/y",Float(0),Float(1e-14f),true),"A resting box can have a tiny vertical contact residual.");
            Check(!CustomMapPhysics.Matches("physics-box/-123/position/x",Float(0),Float(.01f),true),"A displaced physics box still rejects a prefix.");
            Check(!CustomMapPhysics.Matches("physics-box/-123/launch",Float(0),Float(1e-14f),true),"Box gameplay flags are exact.");
            PrefixChecks(Check,Reject);
            RenderRoundingChecks(Check,Reject);
        }
        finally{if(Directory.Exists(root))Directory.Delete(root,true);}
        Console.WriteLine("Custom-map identity and VMAN setup checks passed: "+count);
    }

    private static void PrefixChecks(Action<bool,string> check,Action<Action,string> reject)
    {
        float gravityStep=-50f*.0199999921f*27f;
        string F(float value)=>SimulationTraceComparer.Float(value);
        SimulationSample Sample(int frame,int pu,string phase="frame-end")=>new SimulationSample {Frame=frame,Pu=pu,Phase=phase,
            Fields=new SortedDictionary<string,string>(StringComparer.Ordinal) {
                ["movement/Velocity/y"]=F(0),["movement/Velocity/x"]=F(460),["movement/momentum/y"]=F(0),
                ["movement/recentlyJumped"]="False",["body/position/x"]=F(138),["body/position/y"]=F(56),
                ["body/velocity/y"]=F(0),["random/s0"]="1234",["economy/currencies/0"]="0000000000000000"}};
        SimulationSample[] Expected()=>new[]{Sample(0,0,"start"),Sample(85,1),Sample(86,0),Sample(87,1),Sample(88,0)};
        SimulationSample[] Actual()
        {
            var samples=Expected();
            for(int i=1;i<=2;i++) {samples[i].Fields["movement/Velocity/y"]=F(gravityStep);samples[i].Fields["body/velocity/y"]=F(.000439f);}
            return samples;
        }
        NativePrefixValidator Replay(SimulationSample[] expected,SimulationSample[] actual,bool custom=true,bool solid=true,float? step=null)
        {
            var validator=new NativePrefixValidator(expected,custom);
            foreach(var sample in actual)validator.Match(sample,step ?? gravityStep,solid);
            validator.Complete(); return validator;
        }
        var native=Expected();var reconstructed=Actual();
        var recovered=Replay(native,reconstructed);
        check(recovered.RecoveredContactSamples==2 && recovered.AdditionalVelocityResiduals==2,"A single-PU custom-composite contact clear can recover before the search anchor.");
        check(reconstructed[1].Fields["movement/Velocity/y"]==F(gravityStep) && native[1].Fields["movement/Velocity/y"]==F(0),"Prefix verification never replaces simulated or witnessed state to conceal a mismatch.");
        reject(()=>Replay(native.Take(2).ToArray(),reconstructed.Take(2).ToArray()),"Searching at a mismatching anchor instead of after recovery");
        reject(()=>Replay(native,reconstructed,false),"Contact recovery on a built-in map");
        reject(()=>Replay(native,reconstructed,solid:false),"Contact recovery without a solid contact");
        reject(()=>Replay(native,reconstructed,step:float.NaN),"Contact recovery with invalid gravity");
        reject(()=>Replay(native,reconstructed,step:gravityStep/2),"An unrelated movement-velocity difference");
        void Mutation(string field,string value,int index=1)
        {var actual=Actual();actual[index].Fields[field]=value;Replay(Expected(),actual);}
        reject(()=>Mutation("body/position/y",F(56.001f)),"Intermediate position drift despite a matching final anchor");
        reject(()=>Mutation("body/velocity/y",F(.01f)),"Meaningful intermediate velocity drift");
        reject(()=>Mutation("body/velocity/y",F(.000439f),4),"A contact remainder exceeding the usual bound at the final anchor");
        reject(()=>Mutation("movement/Velocity/x",F(459)),"Unrelated internal movement drift");
        reject(()=>Mutation("random/s0","1235"),"Intermediate RNG drift even if it later clears");
        reject(()=>Mutation("economy/currencies/0","3ff0000000000000"),"Intermediate currency drift even if it later clears");
        reject(()=>Mutation("movement/momentum/y",F(1)),"Different momentum");
        foreach(string field in new[]{"movement/recentlyJumped","movement/momentum/y"}) {
            var expected=Expected();var actual=Actual();
            expected[1].Fields[field]=actual[1].Fields[field]=field.EndsWith("recentlyJumped") ? "True" : F(5);
            reject(()=>Replay(expected,actual),"Recovery while jumping or retaining vertical momentum");
        }
        var stale=Actual();var schedule=Expected();schedule[2].Pu=stale[2].Pu=1;
        reject(()=>Replay(schedule,stale),"A contact mismatch surviving a second PU");
        var noPu=Actual();var noPuExpected=Expected();noPuExpected[1].Pu=noPu[1].Pu=0;
        reject(()=>Replay(noPuExpected,noPu),"A new contact mismatch appearing outside a PU");
        var incomplete=new NativePrefixValidator(Expected(),true);incomplete.Match(Expected()[0],gravityStep,true);
        reject(incomplete.Complete,"Incomplete prefix witnesses");
        var extra=Actual();extra[1].Fields["unknown"]="1";
        reject(()=>Replay(Expected(),extra),"A changed witness field set");
    }

    private static void RenderRoundingChecks(Action<bool,string> check, Action<Action,string> reject)
    {
        // Frame125 Broken, 144 FPS. One body ULP straddles the midpoint of
        // two parent-local floats. Keep the actual bit patterns from the trace.
        const float parent = -48960f;
        var clock = new NativeFrameClock {
            TimeTicks = (long)Math.Round(BitConverter.Int64BitsToDouble(0x405b589c60ddc09f) * NativeFrameClock.Rate),
            FixedTimeTicks = (long)Math.Round(BitConverter.Int64BitsToDouble(0x405b585148f90f20) * NativeFrameClock.Rate)
        };
        SimulationSample[] Trace(bool model, string axis = "x")
        {
            SimulationSample Row(int frame, int pu, string body, string render) => new SimulationSample {
                Frame=frame, Pu=pu, Fields = new SortedDictionary<string,string>(StringComparer.Ordinal) {
                    ["origin/"+axis]="c73f4000", ["body/position/"+axis]=body, ["render/position/"+axis]=render,
                    ["clock/native-time"]="405b589c60ddc09f", ["random/s0"]="1234" }
            };
            string end = model ? "43bdf77b" : "43bdf77a";
            return new[] { Row(124,0,model ? "43b95de2" : "43b95de1","43b8d300"),
                Row(125,1,end,model ? "43ba6c00" : "43ba6b80"), Row(126,0,end,"43bc0480"), Row(127,0,end,"43bd9d80") };
        }
        NativePrefixValidator Replay(SimulationSample[] expected, SimulationSample[] actual, bool custom=true,
            float offset=parent, float? alpha=null)
        {
            var validator = new NativePrefixValidator(expected,custom);
            foreach (var sample in actual)
                validator.Match(sample,-27,false,new MotionVector(offset,offset),alpha ?? clock.Interpolation);
            validator.Complete();
            return validator;
        }
        var native=Trace(false); var model=Trace(true);
        var result=Replay(native,model);
        check(result.RenderRoundingSamples==1 && result.PhysicsResiduals==4 && result.RecoveredContactSamples==0,
            "The recorded and modeled transforms are each explained by their own witnessed body positions.");
        check(native[1].Fields["render/position/x"]=="43ba6b80" && model[1].Fields["render/position/x"]=="43ba6c00",
            "Render verification leaves both traces untouched.");
        check(Replay(Trace(false,"y"),Trace(true,"y")).RenderRoundingSamples==1,"Both render axes support parent-relative rounding.");
        check(Replay(native,native).RenderRoundingSamples==0,"Exact renders need no exception.");
        reject(()=>Replay(native.Take(2).ToArray(),model.Take(2).ToArray()),"Rounded render at search start");
        reject(()=>Replay(native,model,custom:false),"Built-in render rounding");
        reject(()=>Replay(native,model,offset:0),"No player parent");
        reject(()=>Replay(native,model,offset:parent+1),"Parent differs from the floating origin");
        reject(()=>Replay(native,model,offset:float.NaN),"Invalid player parent");
        reject(()=>Replay(native,model,alpha:.5f),"One local step inconsistent with the actual frame clock");
        reject(()=>Replay(native,model,alpha:float.NaN),"Unknown interpolation phase");
        void Change(string field,string value)
        { var altered=Trace(true); altered[1].Fields[field]=value; Replay(native,altered); }
        reject(()=>Change("render/position/x","43ba6c80"),"Two steps of render drift");
        reject(()=>Change("render/position/x","43ba6b00"),"One local step in the wrong direction");
        reject(()=>Change("body/position/x","43bdf780"),"Body drift exceeding the existing bound");
        reject(()=>Change("origin/x","c73f4001"),"A different floating origin");
        reject(()=>Change("clock/native-time","405b589c60ddc09e"),"Clock drift during render rounding");
        reject(()=>Change("random/s0","1235"),"RNG drift during render rounding");
        var noResidual=Trace(false);
        noResidual[1].Fields["render/position/x"]="43ba6c00";
        reject(()=>Replay(native,noResidual),"A render difference with identical underlying body poses");
        var repeated=Trace(true); var original=Trace(false);
        repeated[2].Fields["render/position/x"]="43ba6c00";
        original[2].Fields["render/position/x"]="43ba6b80";
        reject(()=>Replay(original,repeated),"A second consecutive frame with a rounded render discrepancy");
        repeated[1].Fields["render/position/x"]=original[1].Fields["render/position/x"];
        check(Replay(original,repeated).RenderRoundingSamples==1,"Frames between PUs use the last witnessed pair of body poses.");
        original=Trace(false); repeated=Trace(true);
        original[1].Pu=repeated[1].Pu=2;
        reject(()=>Replay(original,repeated),"A missing intermediate PU pose");
    }
}
