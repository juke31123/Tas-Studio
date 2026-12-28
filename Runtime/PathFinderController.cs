using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using Igtap.Tas.Core.Simulation;

namespace Igtap.Tas.Runtime
{
    internal sealed class PathFinderController : IDisposable
    {
        private readonly TasSession _session;
        private readonly string _root;
        private Process _worker;
        private string _directory, _sourceHash;
        private string _workerError="";
        private CheckpointRoute _verificationRoute;
        private int _verifiedCheckpoint;
        private MotionVector? _verificationPosition;
        public SearchBody[] MapGeometry {get;private set;}=Array.Empty<SearchBody>();
        public int MapRevision {get;private set;}
        public MotionVector MapPlayer {get;private set;}
        public string MapKey {get;private set;}="";
        public string ResultMapKey { get; private set; } = "";
        public bool ReconstructingMap => _preparing || _verifying || _replayingRoute || _session.SearchPreview;
        public void CaptureMap()
        {
            if(!CanStart)throw new InvalidOperationException("Pause the TAS and finish pending edits before capturing the map.");
            _session.Adapter.ValidateLoadedMap(_session.RunStartSetup,true);
            if ((_session.Adapter as object) is ISearchMapCapture map) PublishMap(map.CaptureSearchMap(_session));
            else
            {
                var job = new SearchJob { Fps = _session.Movie.FrameRate, Options = Options.Copy() };
                _session.Adapter.CaptureSearch(_session, job);
                PublishMap(job.Geometry);
            }
        }
        private void PublishMap(SearchBody[] geometry)
        {
            MapGeometry = geometry;
            MapPlayer = _session.Adapter.SearchWorldPosition();
            MapKey = _session.Adapter.LoadedMapKey;
            MapRevision++;
        }
        public void SetCheckpoints(SearchCheckpoint[] points)
        {
            if(Busy || _session.SearchPreview)throw new InvalidOperationException("Finish the active search/preview before changing checkpoints.");
            var next=Options.Copy();next.Checkpoints=points==null?throw new ArgumentNullException(nameof(points)):Array.ConvertAll(points,p=>p?.Copy());
            if(points.Length>0){var last=points[points.Length-1]??throw new ArgumentException("Missing checkpoint.");next.GoalX=last.X;next.GoalY=last.Y;next.GoalRadius=last.Radius;next.GoalSet=true;}
            next.Validate(_session.Movie.Frames.Count);Options=next;_verified=false;
            Result=new SearchResult{Status="Checkpoints changed",Message="Run a new search for this ordered route.",CheckpointCount=new CheckpointRoute(next).Count};
        }
        public void AppendCheckpoint(float x,float y,float radius)
        {var points=Options.Checkpoints.ToList();points.Add(new SearchCheckpoint{X=x,Y=y,Radius=radius});SetCheckpoints(points.ToArray());}
        public void SetForbiddenZones(ForbiddenZone[] zones)
        {
            if (Busy || _session.SearchPreview) throw new InvalidOperationException("Finish the active search or preview before changing forbidden zones.");
            var next = Options.Copy();
            next.ForbiddenZones = (ForbiddenZone[])zones?.Clone();
            next.ValidateForbiddenZones();
            Options = next;
            _verified = false;
            Result = new SearchResult { Status = "Forbidden zones changed", Message = "Run a new search to use these zones.",
                CheckpointCount = new CheckpointRoute(next).Count };
        }
        private Movie _source, _previewMovie;
        private bool _preparing, _verifying, _verified, _replayingRoute;
        private double _nextPoll;
        private bool _trackingResources;
        private AbilityResources _resources;
        private string _policyFailure;
        private IEngineSearchCapture _engineCapture;
        private SimulationTrace _enginePrefix;
        private bool _useEngine, _engineBootstrap;
        private string _engineHostError;
        private EngineHostPackage _portableHost;
        private Task<string> _setup;
        private CancellationTokenSource _setupCancellation;
        private bool _portableReady, _setupCancelled;
        private readonly BeamGpuCompatibility _gpu = new BeamGpuCompatibility();
        public SearchOptions Options { get; private set; } = new SearchOptions();
        public SearchResult Result { get; private set; } = new SearchResult();
        public SearchJob Job { get; private set; }
        public bool GameCodeAvailable => _portableHost != null || !string.IsNullOrEmpty(EngineWorkerPath);
        public bool Busy => _setup != null || _preparing || _verifying || _replayingRoute || _worker != null;
        public bool Verifying => _verifying;
        public bool CanAccept => _verified && Result.Inputs.Length > 0 && !Busy && _session.Active && _session.Frozen && !_session.HasPendingEdits;
        public bool CanStart => !Busy && _session.Active && _session.Frozen && _session.CanEditTimeline && !_session.HasPendingEdits;
        public bool CanReplayRoute => !Busy && _session.Active && _session.Frozen && !_session.WaitingForLoad &&
            !_session.HasPendingEdits && (_session.SearchPreview || _session.CanEditTimeline) &&
            _source != null && Job != null && Result.Finished && Result.JobId == Job.Id;
        public string RouteReplayStatus { get; private set; } = "";
        public bool ImprovingRoute => Job?.ImproveRoute == true && Result.JobId == Job.Id;
        public bool GpuSupported => _gpu.Supported;
        internal bool GpuCheckPending => _gpu.Pending;
        public string GpuCompatibility => _gpu.Status;
        internal string WorkerPath { get; set; }
        internal string EngineWorkerPath { get; set; }
        public PathFinderController(TasSession session, string root)
        {
            _session = session; _root = Path.Combine(root, "search");
            Directory.CreateDirectory(_root);
            WorkerPath = Path.Combine(Path.GetDirectoryName(typeof(PathFinderController).Assembly.Location), "Solver", "TasStudio.Solver.exe");
            try {
                EngineWorkerPath=EngineHostLocation.Find(root);
                if (EngineHostPackage.Exists(root) && string.Equals(EngineWorkerPath,
                    Path.Combine(EngineHostPackage.BundledPath(root), "Host", "TasStudio.EngineHost.exe"), StringComparison.OrdinalIgnoreCase))
                    _portableHost = new EngineHostPackage(EngineHostPackage.BundledPath(root), root,
                        Path.GetDirectoryName(AppDomain.CurrentDomain.GetAssemblies().First(a => a.GetName().Name == "Assembly-CSharp").Location));
            }
            catch(Exception error) { _engineHostError=error.Message; }
            if (!string.IsNullOrEmpty(EngineWorkerPath)) Result.Simulator = EngineSearchSpec.Backend;
        }
        public void Open()
        {
            CheckGpuSupport();
            if (!Options.GoalSet && _session.Active && _session.Frozen && !_session.WaitingForLoad) GoalFromPlayer();
        }
        private void CheckGpuSupport()
        {
            bool usesEngine = !string.IsNullOrEmpty(EngineWorkerPath) && (_session.Adapter as object) is IEngineSearchCapture;
            // The portable preparer can run the probe before the user has
            // generated their local game assembly on first search.
            _gpu.Check(usesEngine ? _portableHost?.PreparePath ?? EngineWorkerPath : WorkerPath);
        }
        public void Configure(SearchOptions options)
        {
            if (Busy) throw new InvalidOperationException("Cancel the current search before changing its options.");
            options.Validate(_session.Movie.Frames.Count); Options = options.Copy(); _verified = false;
        }
        public void SetGoal(float x, float y)
        {
            if (Busy || !Movie.Finite(x) || !Movie.Finite(y)) throw new InvalidOperationException("Cannot change this goal while a search is active.");
            Options.GoalX = x; Options.GoalY = y; Options.GoalSet = true; _verified = false;
            if(Options.Checkpoints.Length>0){var last=Options.Checkpoints[Options.Checkpoints.Length-1];last.X=x;last.Y=y;}
            if (Job != null) Result = new SearchResult { Simulator = string.IsNullOrEmpty(EngineWorkerPath) ? SearchJob.Backend : EngineSearchSpec.Backend,
                Status = "Goal changed", Message = "Start a new search for this goal." };
        }
        public void GoalFromPlayer()
        {
            if (!_session.Active || !_session.Frozen || _session.WaitingForLoad || !_session.Adapter.IsAlive)
                throw new InvalidOperationException("Pause the TAS in gameplay to use the current player position as the goal.");
            var position = _session.Adapter.SearchWorldPosition(); SetGoal(position.X, position.Y);
        }
        public void Start(SearchOptions options)
        {
            if (!CanStart) throw new InvalidOperationException("Pause recording or playback and save/discard edits before starting a search.");
            if (options.GpuAssist)
            {
                CheckGpuSupport();
                if (!GpuSupported) throw new InvalidOperationException("GPU Assist. " + GpuCompatibility);
            }
            Configure(options);
            if(_engineHostError!=null) throw new InvalidOperationException(_engineHostError);
            if (options.StartFrame > _session.Cursor) throw new InvalidOperationException("Record or replay through the selected start frame before searching from it.");
            if (_session.Movie.StartState == null) throw new InvalidOperationException("The TAS starting state is unavailable.");
            if (_portableHost != null && !_portableReady)
            {
                _setupCancelled = false;
                _setupCancellation = new CancellationTokenSource();
                var token = _setupCancellation.Token;
                _setup = Task.Run(() => _portableHost.Prepare(token));
                Result = new SearchResult { Simulator = EngineSearchSpec.Backend, Status = "Preparing simulator",
                    Message = "Preparing the simulator from your installed game. First use takes longer; no SDK or separate .NET installation is needed." };
                return;
            }
            StartPrepared();
        }

        public void Improve(string jobId, int index, SearchOptions settings)
        {
            if (!CanStart || Job == null || !Result.Finished || Job.Id != jobId || Result.JobId != jobId ||
                index < 0 || index >= Result.Routes.Length || ResultMapKey != _session.Adapter.LoadedMapKey)
                throw new InvalidOperationException("Select a route from the finished search while the original TAS is paused.");
            CheckSource();
            var inputs = Result.RouteInputs(index);
            if (inputs == null || inputs.Length == 0) throw new InvalidOperationException("This route has no usable inputs.");

            if (settings.Mode != "beam" && settings.Mode != "wave")
                throw new InvalidOperationException("Choose Beam or Wave in Search setup to improve a result.");
            var options = Job.Options.Copy();
            options.Mode = settings.Mode;
            options.Seconds = settings.Seconds;
            options.Workers = settings.Workers;
            options.GpuAssist = settings.GpuAssist;
            options.ExperimentalWorkStealing = settings.ExperimentalWorkStealing;
            options.ExtraWallclipTime = settings.ExtraWallclipTime;
            if (SearchFiles.Hash(options) != SearchFiles.Hash(settings))
                throw new InvalidOperationException("Restore the original start, route, limits, and movement options to improve this result.");
            if (options.GpuAssist && !GpuSupported) throw new InvalidOperationException("GPU Assist. " + GpuCompatibility);
            options.Seed = unchecked(options.Seed + 7919);

            // Same recording, start state and map. Reuse the captured native
            // prefix and give the next worker a copy of the selected inputs.
            var job = Job.CopyForSearch();
            job.Id = Guid.NewGuid().ToString("N"); job.Options = options.Copy();
            job.SeedInputs = (FrameInput[])inputs.Clone(); job.ImproveRoute = true;
            string directory = Path.Combine(_root, job.Id);
            Directory.CreateDirectory(directory);
            File.Copy(Path.Combine(_directory, "original.tas.json"), Path.Combine(directory, "original.tas.json"));
            if (job.Simulator == EngineSearchSpec.Backend)
            {
                string capture = Path.Combine(directory, "engine"); Directory.CreateDirectory(capture);
                foreach (string file in new[] { "native.trace.json", "start.json", "world.json", "animation.json" })
                    File.Copy(Path.Combine(_directory, "engine", file), Path.Combine(capture, file));
            }
            var worker = StartWorker(job, directory);
            Job = job; Options = options; _directory = directory; _worker = worker; _nextPoll = 0;
            _workerError = ""; _verified = false;
            Result = new SearchResult { JobId = job.Id, MovieHash = _sourceHash, Simulator = job.Simulator,
                Status = "Improving selected route", Message = "Searching from the selected inputs across the same checkpoints. The original TAS remains paused." };
        }
        private void StartPrepared()
        {
            _workerError="";
            if (!_session.Active || !_session.Frozen || _session.HasPendingEdits || Options.StartFrame > _session.Cursor)
                throw new InvalidOperationException("Pause the TAS at or after the selected start frame and save edits before searching.");
            _session.Adapter.ValidateLoadedMap(_session.RunStartSetup,true);
            _engineCapture=(_session.Adapter as object) as IEngineSearchCapture;
            _useEngine=!string.IsNullOrEmpty(EngineWorkerPath) && _engineCapture!=null;
            if (Options.Mode=="wave" && !_useEngine) throw new InvalidOperationException("Wave search requires the prepared local game-code host. Chain and beam remain available.");
            if (Options.TryWallclips && !_useEngine) throw new InvalidOperationException("Wallclip trials require the game-code simulator.");
            if (_portableHost != null && !_useEngine) throw new InvalidOperationException("The portable simulator requires the game-code capture adapter.");
            string worker=_useEngine ? EngineWorkerPath : WorkerPath;
            if (!File.Exists(worker)) throw new FileNotFoundException(_useEngine ? "The registered local game-code host is missing. Prepare or register it again." : "The external Solver folder is missing. Install the full Tas Studio package.", worker);
            // Probes/witnesses are immutable; copy mutable frame rows without
            // re-parsing untyped witness values through JSON (which can change
            // float/date representation and therefore the source fingerprint).
            _source = _session.Movie.CopyForEdit(); _sourceHash = SearchFiles.Hash(_source); _verified = false;
            Job = new SearchJob { Options = Options.Copy(), Fps = _source.FrameRate, MovieHash = _sourceHash,
                PrefixHash = SearchFiles.PrefixHash(_source, Options.StartFrame), GameHash = EnvironmentFingerprint.Game(), Scene = _source.Scene,
                CustomMapId=_session.RunStartSetup?.CustomMapId??"",CustomMapName=_session.RunStartSetup?.CustomMapName??"",CustomMapHash=_session.RunStartSetup?.CustomMapHash??"",
                SeedInputs = _source.Frames.Skip(Options.StartFrame).Take(Options.FrameLimit).Select(f => f.Input).ToArray() };
            if(_useEngine) Job.Simulator=EngineSearchSpec.Backend;
            _directory = Path.Combine(_root, Job.Id); Directory.CreateDirectory(_directory);
            SearchFiles.Write(Path.Combine(_directory, "original.tas.json"), _source);
            Result = new SearchResult { JobId = Job.Id, MovieHash = _sourceHash, Simulator=Job.Simulator, Status = "Preparing start",
                Message = "Reconstructing the selected frame. Existing future inputs are retained until you accept a verified result." };
            if(_useEngine)
            {
                _preparing=true; _engineBootstrap=false; _engineCapture.BeginEngineCapture();
                try { _session.PrepareSearchStart(_source,0); }
                catch { _preparing=false; _engineCapture.EndEngineCapture(); _engineCapture=null; throw; }
            }
            else if (_session.Cursor == Options.StartFrame) Launch();
            else { _preparing = true; _session.PrepareSearchStart(_source, Options.StartFrame); }
        }
        private void Launch()
        {
            _preparing = false;
            ResultMapKey = _session.Adapter.LoadedMapKey;
            if(_useEngine)
            {
                if(_enginePrefix==null || _enginePrefix.Inputs.Count!=Options.StartFrame) throw new InvalidOperationException("The native engine prefix is incomplete.");
                string capture=Path.Combine(_directory,"engine");
                _enginePrefix.Validate(); SearchFiles.Write(Path.Combine(capture,"native.trace.json"),_enginePrefix);
                _engineCapture.CaptureEngineSummary(_session,Job);
                if ((_session.Adapter as object) is ISearchMapCapture map)
                    Job.Geometry = map.CaptureSearchMap(_session);
                Job.Simulator=EngineSearchSpec.Backend;
                Job.Engine=new EngineSearchSpec {TraceHash=SimulationTraceComparer.FileHash(Path.Combine(capture,"native.trace.json")),
                    StartHash=SimulationTraceComparer.FileHash(Path.Combine(capture,"start.json")),WorldHash=_enginePrefix.WorldHash,AnimationHash=_enginePrefix.AnimationHash};
                _engineCapture.EndEngineCapture(); _engineCapture=null; _enginePrefix=null;
            }
            else _session.Adapter.CaptureSearch(_session, Job);
            PublishMap(Job.Geometry);
            _worker = StartWorker(Job, _directory);
            Result.Simulator=Job.Simulator; Result.Status = "Searching"; Result.Message = "External exploratory simulation running. The game remains paused."; _nextPoll = 0;
        }
        private Process StartWorker(SearchJob job, string directory)
        {
            if (job.Options.ForbiddenZones.Length != 0) job.Version = 2;
            job.Validate();
            string path = Path.Combine(directory, "job.json"); SearchFiles.Write(path, job);
            bool engine = job.Simulator == EngineSearchSpec.Backend;
            string worker = engine ? EngineWorkerPath : WorkerPath;
            var info = new ProcessStartInfo { FileName = worker, Arguments = (engine ? "solve " : "") + "\"" + path + "\"",
                WorkingDirectory = Path.GetDirectoryName(worker), UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            return Process.Start(info) ?? throw new InvalidOperationException("The external solver did not start.");
        }
        public void ObserveFrame()
        {
            ObserveForbiddenZones();
            if(_verifying && _session.Cursor>=Options.StartFrame && _verificationRoute!=null)
                _verifiedCheckpoint=_verificationRoute.Advance(_verifiedCheckpoint,_session.Adapter.SearchWorldPosition());
            if(!_preparing || !_useEngine || _enginePrefix==null) return;
            int frame=_session.Cursor-1;
            if(frame!=_enginePrefix.Inputs.Count || frame>=Options.StartFrame) throw new InvalidOperationException("Engine prefix capture skipped a frame.");
            _enginePrefix.Inputs.Add(_session.CurrentInput);
            _enginePrefix.Samples.Add(_engineCapture.CaptureEngineFrame(_session,frame,_session.Movie.Frames[frame].FixedTicks));
        }
        public void Tick(double now)
        {
            try
            {
                if(_verifying && _verificationRoute!=null && _session.Mode==SessionMode.Playback && _session.Cursor==Options.StartFrame)
                    _verifiedCheckpoint=_verificationRoute.Advance(_verifiedCheckpoint,_session.Adapter.SearchWorldPosition());
                if (_setup != null && _setup.IsCompleted)
                {
                    var setup = _setup; _setup = null;
                    _setupCancellation.Dispose(); _setupCancellation = null;
                    try { EngineWorkerPath = setup.GetAwaiter().GetResult(); _portableReady = true; }
                    catch (OperationCanceledException) { Result.Status = "Cancelled"; return; }
                    if (_setupCancelled) { Result.Status = "Cancelled"; return; }
                    if (!_session.Active || !_session.Frozen || _session.HasPendingEdits)
                        throw new InvalidOperationException("Simulator prepared. Pause the TAS and save edits before starting a search.");
                    StartPrepared();
                }
                if (_preparing)
                {
                    if (!_session.Active || _session.Mode == SessionMode.Desync) { Cancel(); Result.Message = "Could not reconstruct start: " + _session.Status; return; }
                    if(_useEngine && !_engineBootstrap && _session.Frozen && _session.Cursor==0 && !_session.WaitingForLoad && _session.Mode!=SessionMode.Warmup)
                    {
                        string capture=Path.Combine(_directory,"engine"); _engineCapture.ExportEngineBootstrap(_session,capture);
                        _enginePrefix=SearchFiles.Read<SimulationTrace>(Path.Combine(capture,"native.trace.json"));
                        _enginePrefix.AdvanceMode="before-pacing"; _engineBootstrap=true;
                        if(Options.StartFrame>0) _session.ContinueSearchPreparation(Options.StartFrame);
                    }
                    if ((!_useEngine || _engineBootstrap) && _session.Frozen && _session.Cursor == Options.StartFrame && _session.Mode != SessionMode.Loading && _session.Mode != SessionMode.Warmup) Launch();
                }
                if (_worker != null && now >= _nextPoll)
                {
                    _nextPoll = now + .15;
                    string path = Path.Combine(_directory, "result.json"); bool exited = _worker.HasExited;
                    bool final=File.Exists(path);
                    if (!final) path = Path.Combine(_directory, "progress.json");
                    if (File.Exists(path))
                    {
                        SearchResult incoming;
                        if(!final && !exited)SearchFiles.TryReadProgress(path,out incoming);
                        else incoming=SearchFiles.Read<SearchResult>(path);
                        if (_workerError.Length==0 && incoming != null && incoming.Version == 1 && incoming.JobId == Job.Id && incoming.MovieHash == _sourceHash && incoming.Simulator==Job.Simulator) Result = incoming;
                    }
                    if (exited)
                    {
                        if (_workerError.Length>0)Result.Finished=true;
                        else if (!Result.Finished) { Result.Finished = true; Result.Status = "Worker failed"; Result.Message = "The external worker exited without a valid final result. See search/" + Job.Id + "."; }
                        _worker.Dispose(); _worker = null;
                    }
                }
                if (_replayingRoute)
                {
                    if (_session.Mode == SessionMode.Desync || !_session.Active || _session.Mode == SessionMode.Stopping)
                    {
                        _replayingRoute = false;
                        RouteReplayStatus = "Replay stopped. " + _session.Status;
                    }
                    else if (_session.Mode == SessionMode.Complete && _session.Frozen)
                    {
                        _replayingRoute = false;
                        RouteReplayStatus = "Replay complete. Replay another route or discard the preview to return to the original TAS.";
                    }
                }
                if (_verifying)
                {
                    if (_session.Mode == SessionMode.Desync || !_session.Active || _session.Mode == SessionMode.Stopping)
                    { _verifying = false; Result.Verification = "Rejected"; Result.Message = _session.Status; }
                    else if (_session.Mode == SessionMode.Complete && _session.Frozen)
                    {
                        var at = _session.Adapter.SearchWorldPosition();
                        _verifiedCheckpoint=_verificationRoute.Advance(_verifiedCheckpoint,at);var last=_verificationRoute[_verificationRoute.Count-1];
                        double dx = at.X - last.X, dy = at.Y - last.Y;
                        ObserveResources();
                        _verified = _policyFailure == null && _verifiedCheckpoint==_verificationRoute.Count && dx * dx + dy * dy <= last.Radius*last.Radius;
                        _verifying = false; Result.Verification = _verified ? "Goal verified in game" : "Rejected";
                        Result.CheckpointsReached=_verifiedCheckpoint;Result.CheckpointCount=_verificationRoute.Count;
                        Result.Message = _verified ? "Native replay visited every checkpoint in order and reached the finish. Accept result stages a replacement from frame " + Options.StartFrame + ". Save edits applies it." :
                            _policyFailure ?? "The native replay did not visit every checkpoint in order and finish alive ("+_verifiedCheckpoint+" / "+_verificationRoute.Count+"). Keep the original TAS and adjust the simulation/search.";
                        if (_verified && Result.ImprovementBaselineFrames > Result.Inputs.Length)
                            Result.Verification = "Faster route verified in game";
                        SearchFiles.Write(Path.Combine(_directory, "verification.json"), new { Passed = _verified, At = at, CheckpointsReached=_verifiedCheckpoint, CheckpointCount=_verificationRoute.Count,Job.Options.GoalX, Job.Options.GoalY, Job.Options.GoalRadius,
                            Scope = "Native goal reachability; experimental simulator parity is not certified." });
                    }
                }
            }
            catch (Exception e)
            {
                if(_worker!=null)_workerError=e.Message;
                Cancel(); Result.Status = "Error"; Result.Message = e.Message;
                try{if(_directory!=null && Directory.Exists(_directory))SearchFiles.Write(Path.Combine(_directory,"controller-error.json"),new {Error=e.ToString()});}catch{}
            }
        }
        public void Verify()
        {
            if (Busy || _session.SearchPreview || Result.Inputs.Length == 0 || Job == null) throw new InvalidOperationException("Wait for a candidate and finish the previous preview before verifying it.");
            CheckSource();
            if (SearchFiles.Hash(Options) != SearchFiles.Hash(Job.Options)) throw new InvalidOperationException("Search options changed. Run a new search.");
            ValidateInputs(Result.Inputs);
            _trackingResources = false; _policyFailure = null; _verificationPosition = null;
            _verificationRoute=new CheckpointRoute(Job.Options);_verifiedCheckpoint=0;
            var candidate = Candidate(Result.Inputs);
            _session.PlaySearchCandidate(candidate, verify: true);
            _previewMovie = candidate; _verifying = true; _verified = false; RouteReplayStatus = "";
            Result.Verification = "Verifying in game"; Result.Message = "Native replay of the original prefix and candidate; gameplay inputs are locked.";
        }
        public void ReplayRoute(string jobId, int index)
        {
            if (!CanReplayRoute || Job.Id != jobId)
                throw new InvalidOperationException("Select a route from the finished search while the TAS is paused.");
            var inputs = Result.RouteInputs(index);
            if (inputs == null || inputs.Length == 0) throw new InvalidOperationException("The selected route has no recorded inputs.");
            CheckSource();
            ValidateInputs(inputs);
            var candidate = Candidate(inputs);
            _session.PlaySearchCandidate(candidate, verify: false);
            _previewMovie = candidate; _replayingRoute = true; _verified = false;
            Result.Verification = "Unverified";
            RouteReplayStatus = "Replaying selected route";
        }

        private void ValidateInputs(FrameInput[] inputs)
        {
            var options = Job.Options;
            if (inputs.Length > options.FrameLimit) throw new InvalidOperationException("Candidate exceeds the configured horizon.");
            Buttons allowed = ((options.Abilities & SearchAbilities.Jump) != 0 ? Buttons.Jump : 0) |
                ((options.Abilities & SearchAbilities.Dash) != 0 ? Buttons.Dash : 0);
            if (inputs.Any(input => !Movie.Finite(input.X) || !Movie.Finite(input.Y) || Math.Abs(input.X) > 1 || Math.Abs(input.Y) > 1 ||
                ((input.Held | input.Press | input.Release) & ~allowed) != 0))
                throw new InvalidOperationException("Candidate contains disabled or invalid input actions.");
        }
        private bool CheckingCandidate => _verifying && (_session.Mode == SessionMode.Playback || _session.Mode == SessionMode.Complete) &&
            _session.Cursor >= Options.StartFrame;

        internal void ObserveForbiddenZones()
        {
            if (!CheckingCandidate || _verificationRoute?.HasForbiddenZones != true) return;
            var position = _session.Adapter.SearchWorldPosition();
            _policyFailure ??= _verificationRoute.BlockedBy(_verificationPosition ?? position, position);
            _verificationPosition = position;
        }

        public void ObserveResources()
        {
            ObserveForbiddenZones();
            if (CheckingCandidate) ObserveResources(_session.Adapter.SearchResources(Options.DisabledUpgrades));
        }

        internal void ObserveResources(AbilityResources resources)
        {
            if (!CheckingCandidate) return;
            if (!resources.Alive) _policyFailure ??= "Rejected: native replay died during the searched section.";
            if (_trackingResources) _policyFailure ??= resources.DisabledUse(_resources, Options);
            _trackingResources = true; _resources = resources;
        }

        public void ObserveUpgradeUse(SearchUpgrades upgrade, string message)
        {
            if (CheckingCandidate && (Options.DisabledUpgrades & upgrade) != 0) _policyFailure ??= message;
        }
        private Movie Candidate(FrameInput[] inputs)
        {
            var candidate = _source.CopyForEdit();
            int start = Job.Options.StartFrame;
            candidate.Frames.RemoveRange(start, candidate.Frames.Count - start);
            foreach (var input in inputs) candidate.Frames.Add(new MovieFrame { Input = input });
            candidate.Rerecords++; candidate.Validate(); return candidate;
        }
        private void CheckSource()
        {
            if (_session.HasPendingEdits || _source == null || _session.Movie != _previewMovie && SearchFiles.Hash(_session.Movie) != _sourceHash)
                throw new InvalidOperationException("This TAS changed since the search began. Start a new search.");
            if (EnvironmentFingerprint.Game() != Job.GameHash) throw new InvalidOperationException("The game build changed since export.");
        }
        public Movie Accept()
        {
            if (!CanAccept) throw new InvalidOperationException("Verify this candidate in game before accepting it.");
            CheckSource();
            var candidate = Candidate(Result.Inputs);
            // Restore the original movie as the editor's live baseline before
            // creating the normal undoable draft patch. Keep the native world paused.
            _session.RestoreSearchOriginal(_source);
            _session.StageTimelineEdit(candidate, Options.StartFrame);
            _verified = false; Result.Message = "Candidate staged. Save edits to replace the suffix; Discard keeps the original inputs.";
            return _source;
        }
        public void Cancel()
        {
            _setupCancelled = true; _setupCancellation?.Cancel();
            _engineCapture?.EndEngineCapture(); _engineCapture=null; _enginePrefix=null;
            if (_directory != null && _worker != null) File.WriteAllText(Path.Combine(_directory, "cancel"), "cancel");
            if (_preparing || _verifying || _replayingRoute) _session.PauseSearchOperation();
            _preparing = _verifying = _replayingRoute = false; _verified = false;
            if (RouteReplayStatus.Length == 0) Result.Status = "Cancelled";
            RouteReplayStatus = "";
        }
        public void DiscardPreview()
        {
            Cancel();
            if (_session.SearchPreview && _source != null) _session.DiscardSearchPreview(_source);
        }
        public void Dispose()
        {
            _gpu.Dispose();
            Cancel();
            if (_setup != null)
            {
                var cancellation = _setupCancellation;
                _setup.ContinueWith(task => { var ignored = task.Exception; cancellation?.Dispose(); }, TaskScheduler.Default);
                _setup = null; _setupCancellation = null;
            }
            _worker?.Dispose(); _worker = null; // Cancel file lets a detached worker exit cooperatively.
        }
    }
}
