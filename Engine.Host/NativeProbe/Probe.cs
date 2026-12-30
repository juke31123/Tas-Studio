using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections.Generic;
using HarmonyLib;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.Core.Simulation;
using Recharge.ModApi;
using UnityEngine;
using UnityEngine.LowLevel;

public sealed class EngineProbeMod : IRechargeMod
{
    public string Id => "tas.studio.simulation-probe"; public string DisplayName => "Temporary simulator fidelity capture";
    public Version Version => new Version(1,0,0); GameObject obj;
    public void OnLoad(IRechargeHost host) { obj = new GameObject("Simulator capture"); UnityEngine.Object.DontDestroyOnLoad(obj); obj.AddComponent<EngineProbeBootstrap>(); }
    public void OnUnload() { if (obj != null) UnityEngine.Object.Destroy(obj); }
}
public sealed class EngineProbeBootstrap : MonoBehaviour
{
    void Update()
    {
        if (!AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "TasStudio")) return;
        gameObject.AddComponent<EngineProbe>(); enabled = false;
    }
}
public sealed class GateContactProbe : MonoBehaviour
{
    void OnTriggerEnter2D(Collider2D other) => EngineProbe.GateContact(this, other, "enter");
    void OnTriggerStay2D(Collider2D other) => EngineProbe.GateContact(this, other, "stay");
    void OnTriggerExit2D(Collider2D other) => EngineProbe.GateContact(this, other, "exit");
}
public sealed class EngineProbe : MonoBehaviour
{
    const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
    static readonly string Root = Environment.GetEnvironmentVariable("TAS_STUDIO_SIM_CAPTURE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Tas Studio", "SimulationValidation");
    static EngineProbe Instance; object session; Type capture; SimulationTrace trace;
    int stage, frame, pu, rateIndex; int[] rates = { 30,50,60,100,120,144,165,244,280 };
    double began; string dir, saved; bool failing;
    Movie reference;
    int referenceLimit, referenceCompared, referenceMismatchFrame = -1;
    int referenceCaptureStart;
    bool replayOnly, replayFinished;
    string replayStatus;
    int referenceUnprobed;
    string referenceMismatch;
    float searchGoalX,searchGoalY;
    string searchSourceHash, wallclipReplayHash;
    int searchSourceFrames;
    string[] searchModes={"chain","beam"};int searchModeIndex;
    string SearchMode=>searchModes[searchModeIndex];
    int searchStart = 100, searchEnd = 130;
    int searchWorkers=2;
    string searchChain;
    SearchAbilities searchAbilities;
    SearchCheckpoint[] searchCheckpoints=Array.Empty<SearchCheckpoint>();
    string compactHash,compactName;
    int physicsDiagnosticsEnd;
    int timeoutSeconds = 180;
    int captureFrames;
    FrameInput[] probeInputs;
    PlatformMover[] movers;
    readonly Dictionary<int,bool> moverSleep=new Dictionary<int,bool>();
    Harmony installedHarmony;
    bool shadowCut, shadowRecent;
    bool checkActions;
    bool verifyMenus, menusChecked;
    int actionChecks, groundJumps, wallJumps, airJumps, dashes;
    object Get(string name) => session.GetType().GetProperty(name,Flags).GetValue(session);
    object Call(string name, params object[] args) => session.GetType().GetMethod(name,Flags).Invoke(session,args);
    void Set(string name, object value) => session.GetType().GetField(name,Flags).SetValue(session,value);
    void Queue(Action action) => Call("Queue", (Action)(() => { try { action(); } catch(Exception e) { Fail(e.ToString()); } }));
    string Mode => Get("Mode").ToString(); bool Frozen => (bool)Get("Frozen"); bool Active => (bool)Get("Active"); int Cursor => (int)Get("Cursor");
    void Log(string s) => File.AppendAllText(Path.Combine(Root,"result.log"), DateTime.UtcNow.ToString("O") + " " + s + "\n");
    string SaveHash() => (string)session.GetType().Assembly.GetType("Igtap.Tas.Runtime.EnvironmentFingerprint").GetMethod("Saves",Flags).Invoke(null,null);
    void Fail(string s) { if(failing)return; failing=true; Log("FAIL "+s); try { if(trace!=null && dir!=null){SearchFiles.Write(Path.Combine(dir,"native.trace.json"),trace);TrajectoryProbe.SaveFailure(dir);} }catch(Exception error){Log("Diagnostic save failed: "+error.Message);} try { if(Active)Queue(()=>Call("Stop")); else Application.Quit(); }catch{Application.Quit();} }
    void Start()
    {
        try { InitializeCapture(); }
        catch (Exception error) { Fail(error.ToString()); }
    }
    void InitializeCapture()
    {
        Instance=this; began=Time.realtimeSinceStartupAsDouble;
        verifyMenus = File.Exists(Path.Combine(Root, "verify-menus.txt"));
        replayOnly = File.Exists(Path.Combine(Root, "native-replay-only.txt"));
        if(File.Exists(Path.Combine(Root,"timeout-seconds.txt"))) timeoutSeconds=int.Parse(File.ReadAllText(Path.Combine(Root,"timeout-seconds.txt")));
        if(File.Exists(Path.Combine(Root,"capture-frames.txt")))captureFrames=int.Parse(File.ReadAllText(Path.Combine(Root,"capture-frames.txt")));
        if(File.Exists(Path.Combine(Root,"probe-inputs.json")))
        {
            probeInputs=SearchFiles.Read<FrameInput[]>(Path.Combine(Root,"probe-inputs.json"));
            if(probeInputs.Length < 1 || probeInputs.Length > 20000)throw new InvalidDataException("Expected 1 to 20000 probe frames.");
            captureFrames=probeInputs.Length;
        }
        if(File.Exists(Path.Combine(Root,"search-modes.txt")))searchModes=File.ReadAllText(Path.Combine(Root,"search-modes.txt")).Trim().Split(',');
        if(searchModes.Length<1 || searchModes.Any(m=>m!="chain" && m!="beam" && m!="wave"))throw new InvalidOperationException("Invalid smoke search modes.");
        if(timeoutSeconds<30 || timeoutSeconds>1800) throw new ArgumentOutOfRangeException("Native test timeout");
        if(File.Exists(Path.Combine(Root,"physics-end.txt"))) physicsDiagnosticsEnd=int.Parse(File.ReadAllText(Path.Combine(Root,"physics-end.txt")));
        checkActions=File.Exists(Path.Combine(Root,"action-stats.txt"));
        if(File.Exists(Path.Combine(Root,"search-range.txt"))) {
            var range=File.ReadAllText(Path.Combine(Root,"search-range.txt")).Trim().Split(','); searchStart=int.Parse(range[0]); searchEnd=int.Parse(range[1]);
        }
        if(File.Exists(Path.Combine(Root,"search-workers.txt")))searchWorkers=int.Parse(File.ReadAllText(Path.Combine(Root,"search-workers.txt")));
        if (File.Exists(Path.Combine(Root,"rates.txt"))) rates=File.ReadAllText(Path.Combine(Root,"rates.txt")).Split(',').Select(int.Parse).ToArray();
        if (File.Exists(Path.Combine(Root, "reference.tas.json")))
        {
            reference = SearchFiles.Read<Movie>(Path.Combine(Root, "reference.tas.json"));
            reference.Validate();
            if (reference.StartSetup == null || reference.Frames.Count == 0) throw new InvalidOperationException("A configured nonempty reference TAS is required.");
            if (!replayOnly && (reference.Seed != 12345 || reference.WarmupFrames != 10)) throw new NotSupportedException("This capture driver requires the standard seed and ten-frame bootstrap.");
            referenceLimit = File.Exists(Path.Combine(Root, "reference-end.txt")) ? int.Parse(File.ReadAllText(Path.Combine(Root, "reference-end.txt"))) : reference.Frames.Count;
            referenceCaptureStart = File.Exists(Path.Combine(Root,"reference-start.txt")) ? int.Parse(File.ReadAllText(Path.Combine(Root,"reference-start.txt"))) : 0;
            if (referenceLimit < 1 || referenceLimit > reference.Frames.Count) throw new ArgumentOutOfRangeException("Reference end frame");
            if(referenceCaptureStart<0 || referenceCaptureStart>=referenceLimit)throw new ArgumentOutOfRangeException("Reference capture start frame");
            rates = new[] { reference.FrameRate };
        }
        var harmony = installedHarmony = new Harmony("tas.engine.capture");
        if(checkActions) harmony.Patch(typeof(Movement).GetMethod("getPlayerControlledInput",Flags),
            prefix:new HarmonyMethod(typeof(EngineProbe),nameof(BeforeControlledInput)),postfix:new HarmonyMethod(typeof(EngineProbe),nameof(AfterControlledInput)));
        harmony.Patch(typeof(Movement).GetMethod("FixedUpdate",Flags), prefix:new HarmonyMethod(typeof(EngineProbe),nameof(BeforePu)),postfix:new HarmonyMethod(typeof(EngineProbe),nameof(AfterMovementPu)));
        if(physicsDiagnosticsEnd>0) {
            foreach (string callback in new[] {"OnCollisionEnter2D", "OnCollisionStay2D", "OnCollisionExit2D"})
                harmony.Patch(typeof(Movement).GetMethod(callback, Flags),
                    prefix:new HarmonyMethod(typeof(EngineProbe),nameof(BeforePlayerCollision)),
                    postfix:new HarmonyMethod(typeof(EngineProbe),nameof(AfterPlayerCollision)));
            harmony.Patch(typeof(Movement).GetMethod("Start",Flags),prefix:new HarmonyMethod(typeof(EngineProbe),nameof(BeforePlayerStart)),postfix:new HarmonyMethod(typeof(EngineProbe),nameof(AfterPlayerStart)));
            harmony.Patch(AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="TasStudio").GetType("Igtap.Tas.Runtime.ConfiguredStart").GetMethod("Apply",Flags),
                prefix:new HarmonyMethod(typeof(EngineProbe),nameof(BeforeConfiguredStart)),postfix:new HarmonyMethod(typeof(EngineProbe),nameof(AfterConfiguredStart)));
        }
        if (reference != null && !replayOnly)
        {
            harmony.Patch(typeof(pauseMenuScript).GetMethod("Update", Flags), prefix:new HarmonyMethod(typeof(EngineProbe), nameof(BeforeMenu)), postfix:new HarmonyMethod(typeof(EngineProbe), nameof(AfterMenu)));
            harmony.Patch(typeof(Movement).GetMethod("Update", Flags), prefix:new HarmonyMethod(typeof(EngineProbe), nameof(BeforeMovementUpdate)));
            harmony.Patch(typeof(MonoBehaviour).GetMethod("Invoke", new[] {typeof(string), typeof(float)}), prefix:new HarmonyMethod(typeof(EngineProbe), nameof(TimerScheduled)));
            foreach (string callback in new[] {"cancelJumpBuffer", "cancelJumpCutBuffer", "cancelDashBuffer", "endRecentJump", "reEnableNormalCollider", "deathRespawn", "cancelSpringCutscene"})
                harmony.Patch(typeof(Movement).GetMethod(callback, Flags), prefix:new HarmonyMethod(typeof(EngineProbe), nameof(TimerFired)));
            foreach (var target in new[] {typeof(Movement), typeof(Audio), typeof(PlayerAnimationEventProxy)})
                foreach (var method in target.GetMethods(Flags).Where(m => m.Name == "PlayFootstep" || m.Name == "RelayFootstep" || m.Name == "playSFX" || m.Name == "PlayAudio"))
                    harmony.Patch(method, prefix:new HarmonyMethod(typeof(EngineProbe), nameof(BeforeSound)), postfix:new HarmonyMethod(typeof(EngineProbe), nameof(AfterSound)));
        }
        var loop=PlayerLoop.GetCurrentPlayerLoop();
        if(!After(ref loop,typeof(UnityEngine.PlayerLoop.FixedUpdate.Physics2DFixedUpdate),typeof(AfterPhysicsMarker),AfterPu) ||
            !After(ref loop,typeof(UnityEngine.PlayerLoop.Update.ScriptRunDelayedDynamicFrameRate),typeof(AfterDelayedMarker),AfterDelayed) ||
            !Append(ref loop,typeof(UnityEngine.PlayerLoop.PostLateUpdate),typeof(EndMarker),EndFrame)) throw new Exception("Probe loop phases missing");
        PlayerLoop.SetPlayerLoop(loop); Log("Loaded");
    }
    sealed class AfterPhysicsMarker {} sealed class EndMarker {} sealed class AfterDelayedMarker {}
    static void BeforeMenu(pauseMenuScript __instance) => MenuEvent("before-menu", __instance);
    sealed class ActionCheck
    {
        public PlayerActionAvailability Ready;
        public int Air, Wall, Dashes;
        public bool JumpBuffered, DashBuffered, JumpCut;
    }
    static void BeforeControlledInput(Movement __instance,out ActionCheck __state)
    {
        __state=null;var p=Instance;if(p==null || !p.checkActions || !p.Open) return;
        try {
            var telemetry=AppDomain.CurrentDomain.GetAssemblies().Single(a=>a.GetName().Name=="TasStudio").GetType("Igtap.Tas.Runtime.PlayerTelemetry");
            object[] args={__instance,null,null};var motion=telemetry.GetMethod("Capture",Flags).Invoke(null,args);
            var availability=(PlayerActionAvailability)telemetry.GetMethod("Actions",Flags).Invoke(null,new[]{__instance,motion,args[2]});
            __state=new ActionCheck {Ready=availability,Air=__instance.airJumpsLeft,Wall=__instance.wallJumpsLeft,Dashes=__instance.airDashesLeft,
                JumpBuffered=(bool)typeof(Movement).GetField("jumpBuffer",Flags).GetValue(__instance),
                DashBuffered=(bool)typeof(Movement).GetField("dashBuffer",Flags).GetValue(__instance),
                JumpCut=(bool)typeof(Movement).GetField("jumpCutBuffer",Flags).GetValue(__instance)};
        }catch(Exception error){p.Fail("Action readiness capture: "+error);}
    }
    static void AfterControlledInput(Movement __instance,ActionCheck __state)
    {
        var p=Instance;if(p==null || __state==null || p.failing) return;
        try {
            var before=__state;
            bool jumped=before.JumpBuffered && !(bool)typeof(Movement).GetField("jumpBuffer",Flags).GetValue(__instance);
            bool dashed=__instance.airDashesLeft<before.Dashes;
            if(dashed!=(before.DashBuffered && before.Ready.CanDash)) throw new Exception("Dash readiness disagrees with native consumption.");
            // Readiness means a fresh press, which clears jump cut in Update.
            // An old buffered press plus release may change Y inside this method.
            if(!before.JumpCut && jumped!=(before.JumpBuffered && before.Ready.CanJump)) throw new Exception("Jump readiness disagrees with native consumption.");
            if(jumped && !before.JumpCut && (__instance.airJumpsLeft<before.Air)!=before.Ready.UsesAirJump)
                throw new Exception("Air-jump label disagrees with the consumed native resource.");
            if(jumped){if(__instance.airJumpsLeft<before.Air)p.airJumps++;else if(__instance.wallJumpsLeft<before.Wall)p.wallJumps++;else p.groundJumps++;}
            if(dashed)p.dashes++;
            p.actionChecks++;
        }catch(Exception error){p.Fail("Action readiness at frame "+p.frame+": "+error);}
    }
    static void AfterMenu(pauseMenuScript __instance) => MenuEvent("after-menu", __instance);
    static void BeforeMovementUpdate(Movement __instance) => MenuEvent("before-movement", __instance.pauseMenu);
    static void MenuEvent(string phase, pauseMenuScript menu)
    {
        var p = Instance; if (p == null || !p.Open || p.reference == null || p.frame >= p.reference.Frames.Count ||
            (p.reference.Frames[p.frame].Input.Held & Buttons.Menu) == 0) return;
        File.AppendAllText(Path.Combine(Root, "menu-events.jsonl"), Newtonsoft.Json.JsonConvert.SerializeObject(new {
            p.frame, phase, menu.menuOpen, PlayerPaused=UnityEngine.Object.FindFirstObjectByType<Movement>().GamePaused, Scale=Time.timeScale }) + "\n");
    }
    public static void GateContact(Component gate, Collider2D other, string phase)
    {
        var p = Instance; if (p == null || !p.Open || !other.CompareTag("Player")) return;
        File.AppendAllText(Path.Combine(Root, "contact-events.jsonl"), Newtonsoft.Json.JsonConvert.SerializeObject(new {
            p.frame, p.pu, phase, Gate=gate.GetInstanceID(), Other=other.GetInstanceID(), X=other.transform.position.x, Y=other.transform.position.y,
            ScaleX=other.transform.lossyScale.x, MinX=other.bounds.min.x, MaxX=other.bounds.max.x,
            GateMinX=gate.GetComponent<Collider2D>().bounds.min.x,
            Width=(other as BoxCollider2D)?.size.x, OffsetX=(other as BoxCollider2D)?.offset.x }) + "\n");
    }
    void OnDestroy()
    {
        if(checkActions) SearchFiles.Write(Path.Combine(Root,"action-stats-result.json"),new {Passed=!failing&&actionChecks>0,Checks=actionChecks,GroundJumps=groundJumps,WallJumps=wallJumps,AirJumps=airJumps,Dashes=dashes});
        installedHarmony?.UnpatchAll("tas.engine.capture");
        var loop = PlayerLoop.GetCurrentPlayerLoop(); RemoveProbeMarkers(ref loop); PlayerLoop.SetPlayerLoop(loop);
        if (ReferenceEquals(Instance, this)) Instance = null;
    }
    static void RemoveProbeMarkers(ref PlayerLoopSystem node)
    {
        if (node.subSystemList == null) return;
        var children = new List<PlayerLoopSystem>();
        foreach (var child in node.subSystemList)
        {
            if (child.type == typeof(AfterPhysicsMarker) || child.type == typeof(EndMarker) || child.type == typeof(AfterDelayedMarker)) continue;
            var copy = child; RemoveProbeMarkers(ref copy); children.Add(copy);
        }
        node.subSystemList = children.ToArray();
    }
    static bool After(ref PlayerLoopSystem n,Type target,Type marker,PlayerLoopSystem.UpdateFunction callback)
    { if(n.subSystemList==null)return false; for(int i=0;i<n.subSystemList.Length;i++){if(n.subSystemList[i].type==target){var a=n.subSystemList.ToList();a.Insert(i+1,new PlayerLoopSystem{type=marker,updateDelegate=callback});n.subSystemList=a.ToArray();return true;}if(After(ref n.subSystemList[i],target,marker,callback))return true;}return false; }
    static bool Append(ref PlayerLoopSystem n,Type target,Type marker,PlayerLoopSystem.UpdateFunction callback)
    {if(n.type==target){var a=(n.subSystemList??Array.Empty<PlayerLoopSystem>()).ToList();a.Add(new PlayerLoopSystem{type=marker,updateDelegate=callback});n.subSystemList=a.ToArray();return true;}if(n.subSystemList!=null)for(int i=0;i<n.subSystemList.Length;i++)if(Append(ref n.subSystemList[i],target,marker,callback))return true;return false;}
    bool Open => trace!=null && !failing && (bool)session.GetType().GetField("_frameOpen",Flags).GetValue(session) && !Frozen && Mode=="Recording";
    void Sample(string phase)
    {
        if(frame<referenceCaptureStart)return;
        trace.Samples.Add((SimulationSample)capture.GetMethod("Sample",Flags).Invoke(null,new object[]{session,frame-trace.StartFrame,pu,phase}));
        if(referenceCaptureStart>0 && phase=="frame-end")
        {
            var player=(Movement)Get("Adapter").GetType().GetProperty("Player",Flags).GetValue(Get("Adapter"));
            var info=player.animator.GetCurrentAnimatorStateInfo(0);
            File.AppendAllText(Path.Combine(Root,"animation-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new{Frame=frame,Hash=info.fullPathHash,Time=info.normalizedTime,Speed=player.animator.speed,Parameter=player.animator.GetInteger("Animation")})+"\n");
        }
        if (frame < physicsDiagnosticsEnd) MoverDiagnostic(phase);
    }
    void MoverDiagnostic(string phase)
    {
        if(movers==null) movers=UnityEngine.Object.FindObjectsByType<PlatformMover>(FindObjectsInactive.Include,FindObjectsSortMode.None);
        var fields=new SortedDictionary<string,string>(StringComparer.Ordinal);
        foreach(var mover in movers) {
            if(mover==null) continue;
            string key="mover/"+mover.GetInstanceID();
            SimulationFieldCapture.AddScript(fields,mover,key);
            SimulationFieldCapture.AddVector(fields,key+"/position",mover.transform.position.x,mover.transform.position.y);
            var body=(Rigidbody2D)typeof(PlatformMover).GetField("body",Flags).GetValue(mover);
            if(body!=null) {
                SimulationFieldCapture.AddVector(fields,key+"/body",body.position.x,body.position.y);
                SimulationFieldCapture.AddVector(fields,key+"/velocity",body.linearVelocity.x,body.linearVelocity.y);
            }
        }
        File.AppendAllText(Path.Combine(Root,"mover-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {frame,pu,phase,Fields=fields})+"\n");
    }
    static void BeforePlayerStart(Movement __instance)=>BootstrapPhysics("before-start",__instance);
    static void BeforePlayerCollision(Movement __instance, Collision2D collision, MethodBase __originalMethod) => PlayerCollision(__instance, collision, __originalMethod.Name, "before");
    static void AfterPlayerCollision(Movement __instance, Collision2D collision, MethodBase __originalMethod) => PlayerCollision(__instance, collision, __originalMethod.Name, "after");
    static void PlayerCollision(Movement player, Collision2D collision, string callback, string phase)
    {
        var p=Instance; if(p==null || !p.Open || p.frame>=p.physicsDiagnosticsEnd) return;
        var velocity=player.Velocity;
        var contacts=new List<object>();
        for(int i=0;i<collision.contactCount;i++) {
            var c=collision.GetContact(i);
            contacts.Add(new {X=c.point.x,Y=c.point.y,NX=c.normal.x,NY=c.normal.y,c.separation});
        }
        File.AppendAllText(Path.Combine(Root,"player-collision-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {
            p.frame,p.pu,callback,phase,Other=collision.collider?.GetInstanceID(),Name=collision.collider?.name,
            Velocity=new {velocity.x,velocity.y},Contacts=contacts})+"\n");
    }
    static void AfterPlayerStart(Movement __instance)=>BootstrapPhysics("after-start",__instance);
    static void BeforeConfiguredStart(Movement player)=>BootstrapPhysics("before-configured-start",player);
    static void AfterConfiguredStart(Movement player)=>BootstrapPhysics("after-configured-start",player);
    static void BootstrapPhysics(string phase,Movement player=null)
    {
        var p=Instance;if(p==null || p.physicsDiagnosticsEnd<=0 || p.trace!=null || !p.Active || p.Mode=="Stopping")return;
        player=player ?? UnityEngine.Object.FindFirstObjectByType<Movement>();if(player==null)return;
        var bodies=UnityEngine.Object.FindObjectsByType<Rigidbody2D>(FindObjectsSortMode.None).Where(b=>b.gameObject==player.gameObject || b.GetComponent<PlatformMover>()!=null).Select(b=>new {
            Id=b.GetInstanceID(),b.name,X=b.position.x,Y=b.position.y,TX=b.transform.position.x,TY=b.transform.position.y,Sleeping=b.IsSleeping(),b.simulated,
            Colliders=b.GetComponents<Collider2D>().Select(c=>new {Id=c.GetInstanceID(),c.enabled,c.isTrigger,Width=(c as BoxCollider2D)?.size.x,Height=(c as BoxCollider2D)?.size.y,OffsetX=c.offset.x,OffsetY=c.offset.y}).ToArray()}).ToArray();
        File.AppendAllText(Path.Combine(Root,"bootstrap-physics.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {phase,Mode=p.Mode,Frame=Time.frameCount,Time=Time.timeAsDouble,FixedTime=Time.fixedTimeAsDouble,Bodies=bodies})+"\n");
    }
    static void BeforePu(Movement __instance){ var p=Instance;if(p!=null&&p.Open){p.pu++;p.Sample("before-pu");} else BootstrapPhysics("before-pu",__instance); }
    static void AfterMovementPu(Movement __instance)
    {
        var p=Instance;if(p==null || !p.Open || p.frame>=p.physicsDiagnosticsEnd) return;
        var body=__instance.GetComponent<Rigidbody2D>();
        File.AppendAllText(Path.Combine(Root,"movement-physics-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {
            p.frame,p.pu,VX=SimulationTraceComparer.Float(body.linearVelocity.x),VY=SimulationTraceComparer.Float(body.linearVelocity.y),X=body.position.x,Y=body.position.y})+"\n");
    }
    static void AfterPu(){ var p=Instance;if(p!=null&&p.Open) {p.Sample("after-pu");p.PhysicsDiagnostic();} else BootstrapPhysics("after-pu"); }
    void PhysicsDiagnostic()
    {
        if(frame>=physicsDiagnosticsEnd) return;
        var player=UnityEngine.Object.FindFirstObjectByType<Movement>(); var body=player.GetComponent<Rigidbody2D>();
        var buffer=new ContactPoint2D[64]; int count=body.GetContacts(buffer); var contacts=new List<object>();
        for(int i=0;i<count;i++)
        {
            var c=buffer[i]; contacts.Add(new {Collider=c.collider?.GetInstanceID(),Other=c.otherCollider?.GetInstanceID(),
                X=c.point.x,Y=c.point.y,NX=c.normal.x,NY=c.normal.y,c.separation,c.normalImpulse,c.tangentImpulse});
        }
        File.AppendAllText(Path.Combine(Root,"physics-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {frame,pu,body.mass,body.inertia,Contacts=contacts})+"\n");
        foreach(var mover in movers ?? Array.Empty<PlatformMover>()) {
            if(mover==null || !mover.gameObject.activeInHierarchy) continue;
            var actor=(Rigidbody2D)typeof(PlatformMover).GetField("body",Flags).GetValue(mover);
            int id=mover.GetInstanceID(); bool sleeping=actor.IsSleeping();
            if(moverSleep.TryGetValue(id,out bool wasSleeping) && wasSleeping && !sleeping) {
                var pairs=new List<object>(); int found=actor.GetContacts(buffer);
                for(int j=0;j<found;j++) { var p=buffer[j]; pairs.Add(new {Collider=p.collider?.GetInstanceID(),Name=p.collider?.name,Other=p.otherCollider?.GetInstanceID(),OtherName=p.otherCollider?.name,
                    X=p.point.x,Y=p.point.y,NX=p.normal.x,NY=p.normal.y}); }
                var near=UnityEngine.Object.FindObjectsByType<Rigidbody2D>(FindObjectsSortMode.None).Where(b => b!=actor && Math.Abs(b.position.x-actor.position.x)<256 && Math.Abs(b.position.y-actor.position.y)<256)
                    .Select(b => new {Id=b.GetInstanceID(),b.name,b.bodyType,b.simulated,X=b.position.x,Y=b.position.y,VX=b.linearVelocity.x,VY=b.linearVelocity.y}).ToArray();
                File.AppendAllText(Path.Combine(Root,"mover-wake-events.jsonl"),Newtonsoft.Json.JsonConvert.SerializeObject(new {frame,pu,Id=id,X=actor.position.x,Y=actor.position.y,Contacts=pairs,NearbyBodies=near})+"\n");
            }
            moverSleep[id]=sleeping;
        }
    }
    static void TimerScheduled(MonoBehaviour __instance, string methodName, float time)
    {
        if (!(__instance is Movement)) return;
        TimerEvent("schedule", methodName, time);
        if (Instance?.trace == null) return;
        if (methodName == "cancelJumpCutBuffer") Instance.shadowCut = true;
        if (methodName == "endRecentJump") Instance.shadowRecent = true;
    }
    static void AfterDelayed()
    {
        var p = Instance; if (p?.trace == null || p.Frozen) return;
        if (p.shadowCut) { p.shadowCut = false; TimerEvent("late-schedule", "ShadowCutExpired", .26f); p.Invoke(nameof(ShadowCutExpired), .26f); }
        if (p.shadowRecent) { p.shadowRecent = false; TimerEvent("late-schedule", "ShadowRecentExpired", .03f); p.Invoke(nameof(ShadowRecentExpired), .03f); }
    }
    void ShadowCutExpired() => TimerEvent("call", nameof(ShadowCutExpired), 0);
    void ShadowRecentExpired() => TimerEvent("call", nameof(ShadowRecentExpired), 0);
    static void TimerFired(MethodBase __originalMethod) => TimerEvent("call", __originalMethod.Name, 0);
    static void TimerEvent(string kind, string method, float delay)
    {
        var p = Instance;
        if (p?.trace == null || !p.Active || p.Frozen) return;
        var entry = new { Frame = p.frame, Pu = p.pu, Phase = Time.inFixedTimeStep ? "fixed" : "frame", Kind = kind, Method = method,
            Delay = delay, Time = Time.timeAsDouble, FixedTime = Time.fixedTimeAsDouble, Delta = Time.deltaTime };
        File.AppendAllText(Path.Combine(Root, "timer-events.jsonl"), Newtonsoft.Json.JsonConvert.SerializeObject(entry) + "\n");
    }
    static void BeforeSound(ref string __state)
    {
        var p = Instance;
        if (p?.trace != null && p.Active && !p.Frozen) __state = JsonUtility.ToJson(UnityEngine.Random.state);
    }
    static void AfterSound(MethodBase __originalMethod, string __state)
    {
        var p = Instance;
        if (__state == null || p?.trace == null) return;
        string after = JsonUtility.ToJson(UnityEngine.Random.state);
        if (__state == after) return;
        var entry = new { Frame = p.frame, Pu = p.pu, Phase = Time.inFixedTimeStep ? "fixed" : "frame",
            Method = __originalMethod.DeclaringType.FullName + "." + __originalMethod.Name, Before = __state, After = after };
        File.AppendAllText(Path.Combine(Root, "random-events.jsonl"), Newtonsoft.Json.JsonConvert.SerializeObject(entry) + "\n");
    }
    static void EndFrame()
    {
        var p=Instance; if(p?.trace==null||p.failing||p.Cursor<=p.frame)return;
        try
        {
            var movie=(Movie)p.Get("Movie");
            var recorded = movie.Frames[p.frame];
            if(p.frame>=p.referenceCaptureStart){p.trace.Inputs.Add(recorded.Input);p.trace.PreparedNextFrames.Add(!p.Frozen);p.Sample("frame-end");}
            if (p.reference != null)
            {
                var expected = p.reference.Frames[p.frame];
                string difference = expected.Expected == null ? null : ProbeComparer.Difference(expected.Expected, recorded.Expected);
                if(expected.Expected==null) p.referenceUnprobed++;
                if (difference == null && expected.FixedTicks >= 0 && expected.FixedTicks != recorded.FixedTicks) difference = "Reference PU count differs.";
                if (difference == null && expected.PuPhase >= 0 && Math.Abs(expected.PuPhase - recorded.PuPhase) > .000002) difference = "Reference PU phase differs.";
                if (difference != null && p.referenceMismatch == null)
                { p.referenceMismatch = difference; p.referenceMismatchFrame = p.frame; p.Log("Reference first difference at frame " + p.frame + ": " + difference); }
                p.referenceCompared++;
            }
            p.frame++;p.pu=0;
            if(p.stage==51)
            {TrajectoryProbe.ObserveLive(p.session);p.Set("AuthoredInput",p.InputForFrame());}
            else if(File.Exists(Path.Combine(Root,"trajectory-pu-steps.txt")))TrajectoryProbe.ObserveLive(p.session);
            if (p.reference != null)
            {
                if (p.frame < p.referenceLimit) p.Set("AuthoredInput", p.reference.Frames[p.frame].Input);
                else { p.stage = 3; p.Queue(p.FinishReference); }
                // TogglePause finishes the frame opened at the next loop
                // boundary. Queue one row early to stop at the requested cursor.
                if(p.frame==p.referenceCaptureStart-1 && p.referenceCaptureStart>1){p.stage=5;p.Queue(()=>p.Call("TogglePause"));}
            }
        }
        catch(Exception e){p.Fail(e.ToString());}
    }
    void Update()
    {
        try
        {
            if(session==null){var a=AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x=>x.GetName().Name=="TasStudio");if(a==null)return;session=a.GetType("Igtap.Tas.Runtime.GamePatches").GetField("Session",Flags).GetValue(null);if(session==null)return;capture=a.GetType("Igtap.Tas.Runtime.SimulationCapture");}
            if(failing){if(!Active){Application.Quit();enabled=false;}return;}
            if(Time.realtimeSinceStartupAsDouble-began>timeoutSeconds){Fail("timeout "+Mode);return;}
            if (verifyMenus && !menusChecked)
            {
                if (!(bool)Get("IsMainMenu") || Time.realtimeSinceStartupAsDouble - began < 3) return;
                CheckSettingsMenus(); menusChecked = true;
            }
            if(replayOnly){UpdateNativeReplay();return;}
            if(Mode=="Desync"){Fail(Get("Status").ToString());return;}
            if (reference != null) { UpdateReference(); return; }
            if(stage==0){if(!(bool)Get("IsMainMenu")||Time.realtimeSinceStartupAsDouble-began<3||!HotMapProbe.Ready(Root))return;saved=SaveHash();stage=1;NewRun();}
            else if(stage==1&&Mode=="Recording"&&Frozen)
            {
                // Let Unity's following paused EarlyUpdate settle fixture
                // collider transforms before asking its geometry API to export.
                stage=6;Queue(()=>PreviewInteractionProbe.Prepare(Root));
            }
            else if(stage==6&&Mode=="Recording"&&Frozen)
            {
                stage=2; Queue(()=>{dir=Path.Combine(Root,"fps-"+rates[rateIndex]);capture.GetMethod("Export",Flags).Invoke(null,new object[]{session,dir});HotMapProbe.CheckCapture(session,Root,dir);trace=SearchFiles.Read<SimulationTrace>(Path.Combine(dir,"native.trace.json"));frame=pu=0;Set("UseAuthoredInput",true);Set("AuthoredInput",InputForFrame());if(TrajectoryProbe.Begin(session,Root,rates[rateIndex]))stage=50;else NextFrame();});
            }
            else if(stage==50 && Frozen && TrajectoryProbe.Ready(session,dir))
            {
                if(File.Exists(Path.Combine(Root,"trajectory-live.txt"))) {stage=51;trace.AdvanceMode="continuous";Queue(()=>Call("TogglePause"));}
                else {stage=4;Queue(NextFrame);}
            }
            else if(stage==51 && !Frozen && frame>=(captureFrames>0?captureFrames:rates[rateIndex]))
            {stage=52;Queue(()=>Call("TogglePause"));}
            else if(stage==52 && Frozen)
            {
                stage=3;Queue(()=>{trace.Validate();TrajectoryProbe.Check(trace,dir);TrajectoryProbe.CheckLive(session,dir);PreviewInteractionProbe.Check(trace,dir);SearchFiles.Write(Path.Combine(dir,"native.trace.json"),trace);Log("Captured live trajectory "+rates[rateIndex]+" FPS, "+trace.Inputs.Count+" frames");trace=null;Call("Stop");});
            }
            else if(stage==2&&Frozen&&Cursor==frame)
            {
                if(frame>0 && TrajectoryProbe.ShouldStart(Root,frame)){stage=50;Queue(()=>{Set("AuthoredInput",InputForFrame());TrajectoryProbe.Begin(session,Root,rates[rateIndex],frame);});}
                else if(frame>=(captureFrames>0?captureFrames:rates[rateIndex])){stage=3;Queue(()=>{trace.Validate();TrajectoryProbe.Check(trace,dir);if(File.Exists(Path.Combine(Root,"trajectory-pu-steps.txt")))TrajectoryProbe.CheckLive(session,dir);PreviewInteractionProbe.Check(trace,dir);if(File.Exists(Path.Combine(Root,"runtime-benchmark.txt")))PerformanceProbe.Run(session,dir);SearchFiles.Write(Path.Combine(dir,"native.trace.json"),trace);Log("Captured "+rates[rateIndex]+" FPS, "+trace.Inputs.Count+" frames, "+trace.Samples.Count+" samples");trace=null;Call("Stop");});}
                else {stage=4;Queue(NextFrame);}
            }
            else if(stage==4&&Cursor==frame&&Frozen)stage=2;
            else if(stage==3&&!Active){if(saved!=SaveHash())throw new Exception("Saved progress changed");
                if(File.Exists(Path.Combine(Root,"map-save-owner-test.txt"))){var saves=NavigatorSaves();if(saves.GetProperty("ActiveMapId",Flags).GetValue(null)!=null)throw new Exception("A previous map save still owns the TAS scene.");SearchFiles.Write(Path.Combine(Root,"map-save-isolation.json"),new{Passed=true,PreviousMapOwnerCleared=true,SavedProgressUnchanged=true});}
                if(++rateIndex<rates.Length){stage=1;NewRun();}else{Log("PASS captures complete; original saved progress unchanged");Application.Quit();enabled=false;}}
        }
        catch(Exception e){Fail(e.ToString());}
    }

    void CheckSettingsMenus()
    {
        var type = session.GetType().Assembly.GetType("Igtap.Tas.UI.TasSettingsPanel", true);
        var panel = Resources.FindObjectsOfTypeAll(type).OfType<Component>().FirstOrDefault(c => c.gameObject.scene.IsValid());
        if (panel == null) throw new InvalidOperationException("Tas Studio settings panel is missing from the main menu.");
        object Field(string name) => type.GetField(name, Flags).GetValue(panel);
        void Page(int index) => type.GetMethod("ShowPage", Flags).Invoke(panel, new object[] { index });
        void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
        bool wasOpen = panel.gameObject.activeSelf;
        panel.gameObject.SetActive(true);
        var pages = (GameObject[])Field("_pages");
        var setup = (TasStartSetup)Field("_setup");
        var savedSetup = setup.Clone();
        int previousMode = setup.VmanMode;
        try
        {
            var create = Field("_create");
            Check((bool)create.GetType().GetProperty("interactable").GetValue(create), "Create New TAS should be available on the main menu.");
            void Click(object button)
            {
                var click = button.GetType().GetProperty("onClick").GetValue(button);
                click.GetType().GetMethod("Invoke", Type.EmptyTypes).Invoke(click, null);
            }
            Click(create);
            Check(pages[1].activeSelf && !pages[0].activeSelf, "Create New TAS did not open its setup page.");
            var duration = ((Component)Field("_vmanSeconds")).gameObject;
            var labelType = Field("_tooltipText").GetType();
            string Choose(Transform dropdown, int index)
            {
                Click(dropdown.Find("Header").GetComponent(create.GetType()));
                var list = dropdown.Find("List");
                Check(list.gameObject.activeSelf, "Opening the dropdown should show its list.");
                var rows = list.GetComponentsInChildren(create.GetType(), true).OfType<Component>().ToArray();
                Check(rows.Length > index, "The requested dropdown option is missing.");
                foreach (var row in rows)
                {
                    var text = row.GetComponentInChildren(labelType, true);
                    var textType = text.GetType();
                    var info = textType.GetProperty("textInfo").GetValue(text);
                    int characters = (int)info.GetType().GetField("characterCount").GetValue(info);
                    Check(characters > 0, "A dropdown row has no rendered text: " + textType.GetProperty("text").GetValue(text));
                }
                var selected = rows[index].GetComponentInChildren(labelType, true);
                string value = (string)selected.GetType().GetProperty("text").GetValue(selected);
                Click(rows[index]);
                Check(!list.gameObject.activeSelf, "Picking an option should close its dropdown.");
                var header = dropdown.Find("Header").GetComponentInChildren(labelType, true);
                Check((string)header.GetType().GetProperty("text").GetValue(header) == value, "Dropdown header should show the selected option.");
                return value;
            }
            var starts = ((GameObject)Field("_startDropdown")).transform;
            var dropdowns = pages[1].transform.Cast<Transform>().Where(t => t.name == "Dropdown" && t.gameObject.activeSelf && t != starts).ToArray();
            Check(dropdowns.Length == 2, "Create New TAS should show run mode and recording FPS selectors.");
            Choose(dropdowns[0], 0);
            Check(!duration.activeSelf, "Normal runs should hide VMAN duration.");
            Choose(dropdowns[0], 1);
            Check(duration.activeSelf && setup.VmanMode == 1, "Timed VMAN should apply and show its duration field.");
            string fps = Choose(dropdowns[1], 1);
            Check(int.TryParse(fps, out int chosenFps) && setup.FrameRate == chosenFps, "Choosing an FPS should apply to the recording setup.");
            Choose(starts, 1);
            Check(setup.Course == 1, "Selecting a level should apply to the recording setup.");

            var waitTooltip = ((Component)Field("_tooltip")).gameObject;
            var hoverType = type.Assembly.GetType("Igtap.Tas.UI.TasOptionHover", true);
            var help = duration.GetComponent(hoverType);
            var enter = hoverType.GetMethod("OnPointerEnter", Flags);
            var pointerType = enter.GetParameters()[0].ParameterType;
            var pointer = Activator.CreateInstance(pointerType, new object[] { null });
            pointerType.GetProperty("position").SetValue(pointer, new Vector2(Screen.width / 2f, Screen.height / 2f));
            enter.Invoke(help, new[] { pointer });
            Check(!waitTooltip.activeSelf, "The tooltip should wait briefly after pointer entry.");
            type.GetField("_showHelpAt", Flags).SetValue(panel, 0d);
            type.GetMethod("UpdateTooltip", Flags).Invoke(panel, null);
            var label = Field("_tooltipText");
            string hint = (string)label.GetType().GetProperty("text").GetValue(label);
            Check(waitTooltip.activeSelf && hint.Contains("timed VMAN"), "The in-game control should show its own hover help.");
            Page(2);
            Check(!waitTooltip.activeSelf && pages[2].activeSelf, "Leaving setup should dismiss the tooltip and show saved files.");
            Page(3);
            Check(pages[3].activeSelf, "The keybinds page should open.");
            Log("PASS Tas Studio dropdown text and selections, menu navigation, and tooltip lifecycle");
        }
        finally
        {
            setup.VmanMode = previousMode; setup.FrameRate = savedSetup.FrameRate; setup.Course = savedSetup.Course;
            setup.CustomMapId = savedSetup.CustomMapId; setup.CustomMapName = savedSetup.CustomMapName; setup.CustomMapHash = savedSetup.CustomMapHash;
            Page(0);
            panel.gameObject.SetActive(wasOpen);
        }
    }

    int cursorSearchPass;
    object pausedPlayer;
    void CheckCursorSearch()
    {
        int start = reference.Frames.Count - cursorSearchPass;
        if (stage == 1)
        {
            stage = 31;
            Queue(() =>
            {
                var adapter = Get("Adapter");
                pausedPlayer = adapter.GetType().GetProperty("Player", Flags).GetValue(adapter);
                var at = (MotionVector)adapter.GetType().GetMethod("SearchWorldPosition", Flags).Invoke(adapter, null);
                Search.GetType().GetProperty("EngineWorkerPath",Flags).SetValue(Search, File.ReadAllText(Path.Combine(Root,"cursor-search.txt")).Trim());
                Search.GetType().GetField("_portableHost",Flags).SetValue(Search,null);
                var source = (Movie)Get("Movie");
                source.Name = "engine-probe-cursor-" + Guid.NewGuid().ToString("N");
                searchSourceHash = SearchFiles.Hash(source);
                SearchCall("Start", new SearchOptions { StartFrame = start, Mode = "chain", Chain = "R:4-4",
                    GoalSet = true, GoalX = at.X, GoalY = at.Y, GoalRadius = 80, Horizon = 8, Seconds = 20, Workers = 1 });
                if (start == Cursor && !Frozen) throw new Exception("Search changed the paused state.");
            });
        }
        else if (stage == 31 && !(bool)SearchGet("Busy"))
        {
            var folder = (string)Search.GetType().GetField("_directory",Flags).GetValue(Search);
            File.AppendAllText(Path.Combine(Root,"search-smoke-jobs.txt"),folder+"\n");
            var result = (SearchResult)SearchGet("Result");
            if (result.Inputs.Length != 4) throw new Exception("Cursor search failed: " + result.Message);
            var adapter = Get("Adapter");
            if (cursorSearchPass == 0 && !ReferenceEquals(pausedPlayer, adapter.GetType().GetProperty("Player", Flags).GetValue(adapter)))
                throw new Exception("Search reloaded the live player.");
            var captured = SimulationTrace.Read(Path.Combine(folder,"engine","native.trace.json"));
            if (Cursor != start || !Frozen || Mode != "Recording" || captured.StartFrame != start || captured.Inputs.Count != 0 ||
                captured.Samples.Count != 1 || SearchFiles.Hash((Movie)Get("Movie")) != searchSourceHash)
                throw new Exception("Search did not preserve the source movie and selected cursor.");
            Log("Snapshot at frame " + start + " started a search without prefix inputs.");
            stage = 32;
            Queue(() => SearchCall("Verify"));
        }
        else if (stage == 32 && !(bool)SearchGet("Busy"))
        {
            if (!(bool)SearchGet("CanAccept") || Cursor != start + 4)
                throw new Exception("Native cursor candidate failed: " + ((SearchResult)SearchGet("Result")).Message);
            Log("Verified four new inputs in game from frame " + start + ".");
            cursorSearchPass++;
            stage = 33;
            Queue(() => SearchCall("DiscardPreview"));
        }
        else if (stage == 33 && Frozen && Mode == "Recording" && Cursor == reference.Frames.Count) stage = 1;
    }

    // Replay a saved solution as an ordinary movie. Observe the same end-of-frame
    // boundary as Path finder, before a pause can synchronise Unity transforms.
    readonly List<object> candidateFrames = new List<object>();
    void PrepareCandidate(MovieStore store, string name)
    {
        var job = SearchFiles.Read<SearchJob>(Path.Combine(Root, "job.json"));
        var result = SearchFiles.Read<SearchResult>(Path.Combine(Root, "result.json"));
        job.Validate();
        int start = job.Options.StartFrame;
        if (result.JobId != job.Id || result.MovieHash != job.MovieHash || result.Inputs.Length == 0 ||
            start > reference.Frames.Count || SearchFiles.PrefixHash(reference, start) != job.PrefixHash)
            throw new InvalidDataException("Candidate and reference TAS do not match.");
        reference.Frames.RemoveRange(start, reference.Frames.Count - start);
        foreach (var input in result.Inputs) reference.Frames.Add(new MovieFrame { Input = input });
        reference.Name = name;
        store.Save(name, reference);
        object adapter = Get("Adapter");
        var probe = adapter.GetType().GetMethod("Probe", Flags);
        var position = adapter.GetType().GetMethod("SearchWorldPosition", Flags);
        var resources = adapter.GetType().GetMethod("SearchResources", Flags);
        var buffer = new ContactPoint2D[64];
        Action observe = () => {
            if (Cursor < start) return;
            var player = (Movement)adapter.GetType().GetProperty("Player", Flags).GetValue(adapter);
            int count = player.GetComponent<Rigidbody2D>().GetContacts(buffer);
            var contacts = buffer.Take(count).Select(c => new { Name=c.collider?.name,
                X=c.point.x, Y=c.point.y, NX=c.normal.x, NY=c.normal.y,
                c.normalImpulse, c.tangentImpulse, c.separation }).ToArray();
            candidateFrames.Add(new { Cursor, At = position.Invoke(adapter, null), Player = probe.Invoke(adapter, null),
                Resources = resources.Invoke(adapter, new object[] { job.Options.DisabledUpgrades }), Contacts=contacts });
        };
        session.GetType().GetEvent("FrameCompleted", Flags).GetAddMethod(true).Invoke(session, new object[] { observe });
    }

    void UpdateNativeReplay()
    {
        bool continueEditing = File.Exists(Path.Combine(Root, "continue-editing.txt"));
        if (stage == 0 && (bool)Get("IsMainMenu") && Time.realtimeSinceStartupAsDouble - began >= 3)
        {
            stage = 1; saved = SaveHash();
            Queue(() =>
            {
                string name = "engine-probe-replay-" + Guid.NewGuid().ToString("N");
                var store = (MovieStore)Get("Store");
                if (File.Exists(Path.Combine(Root, "job.json"))) PrepareCandidate(store, name);
                else File.Copy(Path.Combine(Root, "reference.tas.json"), store.PathFor(name));
                Call("LoadNamed", name);
                try
                {
                    if (continueEditing) Call("ContinueEditing");
                    else Call("StartPlayback", -1, false);
                }
                catch (TargetInvocationException error)
                {
                    replayStatus = error.InnerException?.Message ?? error.Message;
                    stage = 3;
                }
            });
        }
        else if (stage >= 31 || stage == 1 && continueEditing && Mode == "Recording" && Frozen &&
            cursorSearchPass < 2 && File.Exists(Path.Combine(Root,"cursor-search.txt")))
        {
            if (Mode == "Desync") throw new Exception(Get("Status").ToString());
            CheckCursorSearch();
        }
        else if (stage == 1 && continueEditing && Mode == "Recording" && Frozen)
        {
            if (Cursor != reference.Frames.Count) throw new InvalidOperationException("The recording branch opened at the wrong frame.");
            stage = 4;
            Queue(() => Call("TogglePause"));
        }
        else if (stage == 4 && Mode == "Recording" && !Frozen && Cursor > reference.Frames.Count)
        {
            var movie = (Movie)Get("Movie");
            replayFinished = movie.Frames.Count == Cursor && movie.Frames[reference.Frames.Count].Expected != null;
            replayStatus = "Resumed paused recording and appended " + (Cursor - reference.Frames.Count) + " frame(s).";
            stage = 3;
            Queue(() => Call("Stop"));
        }
        else if (stage == 1 && (Mode == "Complete" || Mode == "Desync" || !Active))
        {
            replayFinished = !continueEditing && Mode == "Complete" && Cursor == reference.Frames.Count;
            if (replayFinished && File.Exists(Path.Combine(Root, "trace-timeline.txt")))
                SearchFiles.Write(Path.Combine(Root, "timeline.json"), RouteTimeline.Recorded((Movie)Get("Movie"), Cursor));
            replayStatus = Get("Status").ToString();
            stage = 3;
            if (Active) Queue(() => Call("Stop"));
        }
        else if (stage == 3 && !Active)
        {
            bool savedProgressUnchanged = SaveHash() == saved;
            if (candidateFrames.Count > 0) SearchFiles.Write(Path.Combine(Root, "candidate-frames.json"), candidateFrames);
            SearchFiles.Write(Path.Combine(Root, "native-replay.json"), new
            {
                Passed = replayFinished && savedProgressUnchanged, Name = reference.Name, Frame = Cursor,
                Frames = reference.Frames.Count, ContinueEditing = continueEditing, Status = replayStatus, SavedProgressUnchanged = savedProgressUnchanged
            });
            Application.Quit(); enabled = false;
        }
    }
    void NewRun()=>Queue(()=>{capture.GetMethod("BeginHistory",Flags).Invoke(null,null);capture.GetField("CollectHistory",Flags).SetValue(null,true);Set("FileName","engine-probe-"+rates[rateIndex]+"-"+DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
        var setup=new TasStartSetup{Course=1,FrameRate=rates[rateIndex],Dash=true,DoubleJump=true,WallJump=true,OmniDash=true,AirDashes=2,RefillOrbs=true,Zippers=true,Light=true};
        string file=Path.Combine(Root,"configured-start.json");if(File.Exists(file)){var settings=SearchFiles.Read<Newtonsoft.Json.Linq.JObject>(file);setup.CustomMapId=(string)settings["CustomMapId"]??"";if(setup.IsCustomMap)setup.Course=0;setup.VmanMode=(int)settings["VmanMode"];}
        if(HotMapProbe.InstalledId!=null){setup.CustomMapId=HotMapProbe.InstalledId;setup.Course=0;}
        if(File.Exists(Path.Combine(Root,"map-save-owner-test.txt"))){var saves=NavigatorSaves();saves.GetProperty("ActiveMapId",Flags).SetValue(null,setup.CustomMapId);saves.GetProperty("StartedFresh",Flags).SetValue(null,false);}
        Call("StartConfiguredRecording",setup);});
    static Type NavigatorSaves()=>AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("Recharge.Module.Maps.MapSaves")??a.GetType("MapSaves")).First(t=>t!=null);
    FrameInput InputForFrame(){if(probeInputs!=null)return frame<probeInputs.Length?probeInputs[frame]:default;
        int fps=rates[rateIndex];var input=new FrameInput{X=1};if(frame>=fps/10&&frame<fps/5)input.Held|=Buttons.Jump;
        if(checkActions){if(frame==fps*7/10)input.Held|=Buttons.Jump;if(frame==fps*6/5)input.Held|=Buttons.Dash;}
        else if(frame==fps*2/5)input.Held|=Buttons.Dash;return PreviewInteractionProbe.Input(frame,input);}
    void NextFrame(){Set("AuthoredInput",InputForFrame());Call(File.Exists(Path.Combine(Root,"trajectory-pu-steps.txt")) && frame%2==0?"StepPu":"Step");}

    void UpdateReference()
    {
        if(stage==50)
        {
            if(Frozen && TrajectoryProbe.Ready(session,dir)){stage=51;trace.AdvanceMode="continuous";Queue(()=>Call("TogglePause"));}
            return;
        }
        if(stage==51)return;
        if(stage>=20){UpdateCompactReplay();return;}
        if(stage>=10) { UpdateSearchSmoke(); return; }
        if (stage == 0)
        {
            if (!(bool)Get("IsMainMenu") || Time.realtimeSinceStartupAsDouble - began < 3) return;
            saved = SaveHash(); stage = 1;
            Queue(() =>
            {
                capture.GetMethod("BeginHistory",Flags).Invoke(null,null);
                capture.GetField("CollectHistory", Flags).SetValue(null, true);
                Set("FileName", "engine-probe-reference-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
                Call("StartConfiguredRecording", reference.StartSetup.Clone());
                var movie = (Movie)Get("Movie");
                if (movie.GameHash != reference.GameHash) throw new InvalidOperationException("Reference TAS belongs to another game assembly.");
            });
        }
        else if (stage == 1 && Mode == "Recording" && Frozen)
        {
            stage = 2;
            Queue(() =>
            {
                var actual = (Movie)Get("Movie");
                string difference = ProbeComparer.Difference(reference.StartState, actual.StartState);
                if (difference == null && !reference.WarmupFixedTicks.SequenceEqual(actual.WarmupFixedTicks)) difference = "Reference warmup PU schedule differs.";
                if (difference == null && Math.Abs(reference.StartPuPhase - actual.StartPuPhase) > .000002) difference = "Reference starting PU phase differs.";
                if (difference != null) { referenceMismatch = "Starting state: " + difference; referenceMismatchFrame = -1; Log(referenceMismatch); }
                dir = Path.Combine(Root, "fps-" + reference.FrameRate);
                if(referenceCaptureStart==0)CaptureReference();
                else trace=new SimulationTrace(); // Advance to the chosen section without retaining earlier full-state samples.
                if (physicsDiagnosticsEnd > 0) CollisionProbe.Capture(Root, ((Movement)Get("Adapter").GetType().GetProperty("Player",Flags).GetValue(Get("Adapter"))).gameObject.layer);
                trace.AdvanceMode = "continuous";
                foreach (var gate in UnityEngine.Object.FindObjectsByType<startGate>(FindObjectsSortMode.None)) gate.gameObject.AddComponent<GateContactProbe>();
                frame = pu = 0;
                Set("UseAuthoredInput", true); Set("AuthoredInput", reference.Frames[0].Input);
                if(referenceCaptureStart==1){stage=5;Call("Step");}
                else if(referenceCaptureStart==0 && TrajectoryProbe.Begin(session,Root,rates[rateIndex],frame))stage=50;
                else Call("TogglePause");
                Log("Reference " + reference.Name + ": capturing [0," + referenceLimit + ") at " + reference.FrameRate + " FPS.");
            });
        }
        else if(stage==5 && Frozen)
        {
            stage=2;
            Queue(()=>{if(Cursor!=referenceCaptureStart)throw new Exception("Late capture did not pause at the requested frame.");CaptureReference();
                if(TrajectoryProbe.Begin(session,Root,rates[rateIndex],frame))stage=50;else Call("TogglePause");});
        }
        else if (stage == 3 && !Active)
        {
            if (saved != SaveHash()) throw new Exception("Saved progress changed");
            Log("PASS captures complete; original saved progress unchanged"); Application.Quit(); enabled = false;
        }
    }

    void CaptureReference()
    {
        capture.GetMethod("Export",Flags).Invoke(null,new object[]{session,dir});
        trace=SearchFiles.Read<SimulationTrace>(Path.Combine(dir,"native.trace.json"));
        trace.AdvanceMode="continuous";
    }

    void FinishReference()
    {
        BenchmarkRuntime();
        if(File.Exists(Path.Combine(Root,"trajectory-smoke.txt"))){TrajectoryProbe.Check(trace,dir);TrajectoryProbe.CheckLive(session,dir);}
        trace.Validate(); SearchFiles.Write(Path.Combine(dir, "native.trace.json"), trace);
        var adapter = Get("Adapter");
        var goal = (MotionVector)adapter.GetType().GetMethod("SearchWorldPosition", Flags).Invoke(adapter, null);
        SearchFiles.Write(Path.Combine(dir, "reference-comparison.json"), new {
            Name = reference.Name, FrameRate = reference.FrameRate, StartFrame = 0, EndFrame = referenceLimit,
            ComparedFrames = referenceCompared, Passed = referenceMismatch == null,
            UnprobedSourceFrames=referenceUnprobed,
            FirstDifferenceFrame = referenceMismatchFrame, Difference = referenceMismatch,
            GoalWorldX = goal.X, GoalWorldY = goal.Y,
            SourceHash = SimulationTraceComparer.FileHash(Path.Combine(Root, "reference.tas.json"))
        });
        Log("Captured " + reference.FrameRate + " FPS, " + trace.Inputs.Count + " frames, " + trace.Samples.Count + " samples; original-reference comparison " + (referenceMismatch == null ? "passed" : "differs"));
        if(File.Exists(Path.Combine(Root,"search-smoke.txt")))
        {
            if (WallclipSmoke)
            {
                var before = reference.Frames[searchStart - 1].Expected;
                var after = reference.Frames[searchEnd - 1].Expected;
                if (referenceMismatch != null || before == null || after == null || after.Grounded ||
                    after.VelocityY <= 500 || after.Y - before.Y < 15)
                    throw new InvalidOperationException("WallclipSmoke needs a verified reference that jumps up the wall.");
                searchAbilities = SearchAbilities.Jump;
            }
            else
            {
                var input=trace.Inputs[searchStart];
                if((input.X!=-1 && input.X!=0 && input.X!=1) || (input.Y!=-1 && input.Y!=0 && input.Y!=1) || (input.Held & ~(Buttons.Jump|Buttons.Dash))!=0 ||
                    trace.Inputs.Skip(searchStart).Take(searchEnd-searchStart).Any(i => i.X!=input.X || i.Y!=input.Y || i.Held!=input.Held))
                    throw new InvalidOperationException("SearchSmoke requires a constant digital input segment with optional Jump/Dash.");
                searchAbilities=SearchAbilities.None;
                searchChain=(input.Y>0 ? "U" : input.Y<0 ? "D" : "")+(input.X>0 ? "R" : input.X<0 ? "L" : "");
                if(searchChain.Length==0) searchChain="N";
                if(input.Down(Buttons.Jump)) {searchChain+="+J";searchAbilities|=SearchAbilities.Jump|SearchAbilities.AirJump|SearchAbilities.WallJump;}
                if(input.Down(Buttons.Dash)) {searchChain+="+Dash";searchAbilities|=SearchAbilities.Dash;}
                int duration=searchEnd-searchStart;
                searchChain+=":"+Math.Max(1,duration-2)+"-"+(duration+2);
            }
            var end=trace.Samples.Last(s => s.Frame==searchEnd-1 && s.Phase=="frame-end");
            float Number(string key) => BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToInt32(end.Fields[key],16)),0);
            searchGoalX=Number("body/position/x")-Number("origin/x"); searchGoalY=Number("body/position/y")-Number("origin/y");
            if(File.Exists(Path.Combine(Root,"search-checkpoints.txt")))
            {
                searchCheckpoints=Enumerable.Range(1,3).Select(part=>{
                    int at=searchStart+(searchEnd-searchStart)*part/3-1;
                    var sample=trace.Samples.Last(s=>s.Frame==at&&s.Phase=="frame-end");
                    float Value(string key)=>BitConverter.ToSingle(BitConverter.GetBytes(Convert.ToInt32(sample.Fields[key],16)),0);
                    return new SearchCheckpoint{X=Value("body/position/x")-Value("origin/x"),Y=Value("body/position/y")-Value("origin/y"),Radius=1};
                }).ToArray();
            }
            trace=null; stage=10; Call("TogglePause"); return;
        }
        trace = null; FinishRecording();
    }

    void FinishRecording()
    {
        if(File.Exists(Path.Combine(Root,"compact-replay.txt")))
        {
            if(!Frozen)Call("TogglePause");Call("Save");
            compactHash=SearchFiles.Hash((Movie)Get("Movie"));compactName=(string)session.GetType().GetField("FileName",Flags).GetValue(session);
            stage=20;Log("Saved compact movie; preparing native reload and two-pass replay audit.");
        }
        else stage=3;
        Call("Stop");
    }
    void UpdateCompactReplay()
    {
        if(stage==20&&!Active&&(bool)Get("IsMainMenu"))
        {
            stage=21;Queue(()=>{
                Call("LoadNamed",compactName);
                if(SearchFiles.Hash((Movie)Get("Movie"))!=compactHash)throw new InvalidDataException("Compact file changed its expanded movie fingerprint.");
                var audit=Get("Audit");audit.GetType().GetMethod("Start",Flags).Invoke(audit,null);stage=22;
                Log("Loaded compact movie with identical fingerprint; auditing continuous and frame-stepped native playback.");
            });
        }
        else if(stage==22)
        {
            var audit=Get("Audit");if((bool)audit.GetType().GetProperty("Running",Flags).GetValue(audit))return;
            string result=(string)audit.GetType().GetProperty("Result",Flags).GetValue(audit);
            if(!result.StartsWith("PASS:",StringComparison.Ordinal))throw new InvalidOperationException("Compact replay audit failed: "+result);
            string report=(string)audit.GetType().GetProperty("ReportPath",Flags).GetValue(audit);
            File.Move(report,Path.Combine(Root,"compact-replay.json"));stage=3;Log("PASS compact file reload: "+result);
        }
    }

    void BenchmarkRuntime()
    {
        string parser=Path.Combine(Root,"progress-parser.json");SearchFiles.Write(parser,new SearchResult());
        if(SearchFiles.Read<SearchResult>(parser).NearestDistance!=double.MaxValue)throw new InvalidOperationException("Native progress parser changed the unknown-distance sentinel.");
        long allocationBefore=GC.GetAllocatedBytesForCurrentThread();GC.KeepAlive(new byte[4096]);
        bool allocationSupported=GC.GetAllocatedBytesForCurrentThread()>allocationBefore;
        var adapter=Get("Adapter");
        var probe=adapter.GetType().GetMethod("Probe",Flags);
        var world=adapter.GetType().GetMethod("CaptureWorld",Flags);
        object Measure(MethodInfo method,int count)
        {
            method.Invoke(adapter,null);
            string expected=SearchFiles.Hash(method.Invoke(adapter,null));
            long allocated=GC.GetAllocatedBytesForCurrentThread();
            var clock=System.Diagnostics.Stopwatch.StartNew();
            object last=null;
            for(int i=0;i<count;i++)last=method.Invoke(adapter,null);
            clock.Stop();allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
            if(SearchFiles.Hash(last)!=expected)throw new InvalidOperationException("A paused runtime benchmark mutated its observations.");
            return new {Count=count,Milliseconds=clock.Elapsed.TotalMilliseconds,MillisecondsPerCall=clock.Elapsed.TotalMilliseconds/count,
                AllocatedBytes=allocationSupported?(long?)allocated:null,BytesPerCall=allocationSupported?(double?)(allocated/(double)count):null,Hash=expected};
        }
        SearchFiles.Write(Path.Combine(Root,"runtime-benchmark.json"),new {Player=Measure(probe,256),World=Measure(world,16),
            AllocationCounterSupported=allocationSupported,Scope="Paused main-thread observations; excludes game, rendering and pacing. No forced GC. Unsupported Mono allocation counters are null."});
    }
    object Search => Get("PathFinder");
    bool WallclipSmoke => File.Exists(Path.Combine(Root, "search-wallclip.txt"));
    object SearchGet(string name) => Search.GetType().GetProperty(name,Flags).GetValue(Search);
    object SearchCall(string name,params object[] args) => Search.GetType().GetMethod(name,Flags).Invoke(Search,args);
    void UpdateSearchSmoke()
    {
        bool wallclip = WallclipSmoke;
        bool gpu = SearchMode == "beam" && File.Exists(Path.Combine(Root, "search-gpu.txt"));
        bool gpuUnavailable = SearchMode == "beam" && File.Exists(Path.Combine(Root, "search-gpu-unavailable.txt"));
        bool checkGpu = gpu || gpuUnavailable;
        if(stage==10 && Frozen && Mode=="Recording")
        {
            stage=14;
            Queue(() => {
                string executable=File.ReadAllText(Path.Combine(Root,"search-smoke.txt")).Trim();
                Search.GetType().GetProperty("EngineWorkerPath",Flags).SetValue(Search,executable);
                string package=Path.GetDirectoryName(Path.GetDirectoryName(executable));
                if(File.Exists(Path.Combine(package,"package.json")))
                {
                    // Exercise the mod's real background preparation path from
                    // an isolated extracted package, without installing that
                    // package over the user's existing mod/data directory.
                    var type=Search.GetType().Assembly.GetType("Igtap.Tas.Core.Search.EngineHostPackage",true);
                    var portable=Activator.CreateInstance(type,package,Path.Combine(Root,"portable-setup"),Path.GetDirectoryName(typeof(Movement).Assembly.Location));
                    Search.GetType().GetField("_portableHost",Flags).SetValue(Search,portable);
                }
                if (checkGpu) SearchCall("Open");
            });
        }
        else if (stage == 14)
        {
            if (checkGpu && (bool)SearchGet("GpuCheckPending")) return;
            if (gpu && !(bool)SearchGet("GpuSupported"))
                throw new InvalidOperationException("GPU compatibility check failed. " + SearchGet("GpuCompatibility"));
            if (gpu) Log("GPU compatibility check passed. " + SearchGet("GpuCompatibility"));
            if (gpuUnavailable && (bool)SearchGet("GpuSupported"))
                throw new InvalidOperationException("The GPU check reported support when a GPU should be unavailable.");
            stage = 11;
            Queue(() => {
                var source=(Movie)Get("Movie"); searchSourceHash=SearchFiles.Hash(source); searchSourceFrames=source.Frames.Count;
                wallclipReplayHash = null;
                SearchFiles.Write(Path.Combine(Root,"search-before.tas.json"),source);
                bool checkpointBudgets=File.Exists(Path.Combine(Root,"search-checkpoint-budgets.txt"));
                var options = new SearchOptions {StartFrame=searchStart,GoalSet=true,GoalX=searchGoalX,GoalY=searchGoalY,GoalRadius=1,
                    Horizon=checkpointBudgets?1:searchEnd-searchStart+2,Seconds=checkpointBudgets?3:20,Workers=searchWorkers,
                    UseFrameTarget=checkpointBudgets,FrameAllowance=searchEnd-searchStart+10,SecondsPerCheckpoint=checkpointBudgets,
                    UseCheckpointLookahead=checkpointBudgets,CheckpointLookaheadFrames=12,
                    ExperimentalWorkStealing=File.Exists(Path.Combine(Root,"search-stealing.txt")),
                    GpuAssist=gpu || gpuUnavailable,
                    GlitchPolicy=wallclip ? SearchOptions.WallclipPolicy : "none",
                    BeamWidth=16,Mode=SearchMode,Chain=searchChain,Abilities=searchAbilities,Checkpoints=searchCheckpoints};
                if (gpuUnavailable)
                {
                    try
                    {
                        SearchCall("Start", options);
                        throw new Exception("The controller accepted GPU Assist without a compatible GPU.");
                    }
                    catch (TargetInvocationException error) when (error.InnerException is InvalidOperationException unavailable &&
                        unavailable.Message.StartsWith("GPU Assist.", StringComparison.Ordinal))
                    {
                        Log("Unavailable GPU rejected. " + SearchGet("GpuCompatibility"));
                    }
                    options.GpuAssist = false;
                }
                SearchCall("Start", options);
                if (wallclip)
                {
                    // This test must discover new inputs, without borrowing the recorded clip as a seed.
                    ((SearchJob)SearchGet("Job")).SeedInputs = Array.Empty<FrameInput>();
                }
                Log("Started native controller -> engine host " + SearchMode + " search.");
            });
        }
        else if(stage==11 && !(bool)SearchGet("Busy"))
        {
            File.AppendAllText(Path.Combine(Root,"search-smoke-jobs.txt"),(string)Search.GetType().GetField("_directory",Flags).GetValue(Search)+"\n");
            var result=(SearchResult)SearchGet("Result");
            if(!result.Finished || result.Inputs.Length==0 || result.Simulator!=EngineSearchSpec.Backend) throw new InvalidOperationException("Engine search smoke failed: " + result.Status + " / " + result.Message);
            var completedJob=(SearchJob)SearchGet("Job");
            if (wallclip && (result.WallclipTrials == 0 || completedJob.SeedInputs.Length != 0))
                throw new InvalidOperationException("WallclipSmoke did not exercise unseeded wallclip trials.");
            if (result.Routes.Length == 0 || !result.Routes[0].Winner ||
                result.Routes[0].Frames != result.Inputs.Length || result.Routes[0].Path.Length < 2)
                throw new InvalidOperationException("Search did not return a winning path for the route inspector.");
            if(completedJob.Options.GpuAssist&&(result.GpuRollouts==0||result.GpuProposals==0))
                throw new InvalidOperationException("GPU Assist did not screen a batch and send a proposal to the CPU. " + result.GpuStatus);
            if(SearchMode=="beam"&&!completedJob.Options.SecondsPerCheckpoint&&result.Seconds<completedJob.Options.Seconds)
                throw new InvalidOperationException("Beam ended before its full search-time budget.");
            SearchFiles.Write(Path.Combine(Root,"search-after.tas.json"),(Movie)Get("Movie"));
            if(SearchFiles.Hash((Movie)Get("Movie"))!=searchSourceHash) throw new InvalidOperationException("Search changed the source movie before acceptance.");
            stage=12; Queue(() => SearchCall("Verify")); Log("Verifying engine candidate in the native game.");
        }
        else if(stage==12 && !(bool)SearchGet("Busy"))
        {
            if(!(bool)SearchGet("CanAccept")) throw new InvalidOperationException("Native verification rejected engine candidate: " + ((SearchResult)SearchGet("Result")).Message);
            if (wallclip)
            {
                var adapter = Get("Adapter");
                var player = (Movement)adapter.GetType().GetProperty("Player", Flags).GetValue(adapter);
                if (player.Velocity.y <= 500 || player.wallJumpMovementLockRemaining >= 0)
                    throw new InvalidOperationException("Expected a native normal-strength jump from the airborne wallclip section.");
                var probe = adapter.GetType().GetMethod("Probe", Flags).Invoke(adapter, null);
                var world = adapter.GetType().GetMethod("CaptureReplayWorld", Flags).Invoke(adapter, null);
                string hash = SearchFiles.Hash(new { probe, world });
                if (wallclipReplayHash == null)
                {
                    wallclipReplayHash = hash;
                    stage = 15;
                    Queue(() =>
                    {
                        // Replay the same candidate against its immutable
                        // source. Rebuilding the editable recording can update
                        // probes and deliberately invalidate the search hash.
                        var original = (Movie)Search.GetType().GetField("_source", Flags).GetValue(Search);
                        Call("RestoreSearchOriginal", original);
                        SearchCall("Verify");
                        stage = 12;
                        Log("Replaying the same wallclip candidate to compare native end states.");
                    });
                    return;
                }
                if (hash != wallclipReplayHash)
                    throw new InvalidOperationException("The same wallclip candidate produced a different native replay state.");
            }
            stage=13;
            Queue(() => {
                SearchCall("Accept");
                if(!(bool)Get("HasPendingEdits") || SearchFiles.Hash((Movie)Get("Movie"))!=searchSourceHash || ((Movie)Get("Movie")).Frames.Count!=searchSourceFrames)
                    throw new InvalidOperationException("Accept must stage a draft and retain the original input suffix until Save edits.");
                var result=(SearchResult)SearchGet("Result"); var job=(SearchJob)SearchGet("Job");
                if(job.Options.SecondsPerCheckpoint&&(result.CheckpointsReached!=job.Options.Checkpoints.Length||result.Inputs.Length<=job.Options.Horizon||result.Inputs.Length>job.Options.FrameLimit||result.LookaheadSimulatedFrames==0))
                    throw new InvalidOperationException("Checkpoint budget smoke did not exercise the allowance, ordered stages and lookahead.");
                SearchFiles.Write(Path.Combine(Root,"search-"+SearchMode+"-smoke.json"),new {Passed=true,job.Id,job.Fps,job.Simulator,NativeVerified=true,DraftStaged=true,
                    OriginalInputsRetained=true,Frames=result.Inputs.Length,result.Evaluated,result.Refinements,result.CheckpointsReached,result.CheckpointCount,result.LookaheadSimulatedFrames,result.Seconds,RequestedSeconds=job.Options.Seconds,
                    result.GpuStatus,result.GpuRollouts,result.GpuProposals,result.WallclipTrials,
                    DeterministicWallclipReplay = wallclip && wallclipReplayHash != null,
                    job.Options.UseFrameTarget,job.Options.FrameAllowance,job.Options.SecondsPerCheckpoint,job.Options.CheckpointLookaheadFrames,GoalX=searchGoalX,GoalY=searchGoalY});
                Log("PASS engine " + SearchMode + " candidate verified in game; acceptance staged only a draft.");
                Call("DiscardTimelineEdits");
            });
        }
        else if(stage==13 && Frozen && Mode=="Recording" && !(bool)Get("HasPendingEdits"))
        {
            if(++searchModeIndex<searchModes.Length)stage=10;
            else {SearchFiles.Write(Path.Combine(Root,"search-smoke.json"),new {Passed=true,Modes=searchModes}); stage=3; Queue(FinishRecording);}
        }
    }
}
