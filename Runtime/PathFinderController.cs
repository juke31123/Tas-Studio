using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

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
        private VerificationDiagnostics _diagnostics;
        private int _replayIndex;
        private int NativeCheckpoints => _diagnostics.CheckpointsReached;
        private MotionVector? _verificationPosition;
        public SearchBody[] MapGeometry {get;private set;}=Array.Empty<SearchBody>();
        public LevelPair[] MapLevels {get; private set;} = Array.Empty<LevelPair>();
        private ILevelCapture Levels => (_session.Adapter as object) as ILevelCapture;
        private int _replayCourse, _finishCursor = -1;
        public int MapRevision {get;private set;}
        public MotionVector MapPlayer {get;private set;}
        public RouteTimeline Recorded { get; private set; } = RouteTimeline.Empty;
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
            MapLevels = Levels?.CaptureLevels() ?? Array.Empty<LevelPair>();
            MapPlayer = _session.Adapter.SearchWorldPosition();
            Recorded = RouteTimeline.Recorded(_session.Movie, _session.Cursor);
            MapKey = _session.Adapter.LoadedMapKey;
            MapRevision++;
        }
        public void SetCheckpoints(SearchCheckpoint[] points)
        {
            if(Busy || _session.SearchPreview)throw new InvalidOperationException("Finish the active search/preview before changing checkpoints.");
            var next=Options.Copy();next.Checkpoints=points==null?throw new ArgumentNullException(nameof(points)):Array.ConvertAll(points,p=>p?.Copy());
            if(points.Length>0){var last=points[points.Length-1]??throw new ArgumentException("Missing checkpoint.");next.GoalX=last.X;next.GoalY=last.Y;next.GoalRadius=last.Radius;next.GoalSet=true;}
            next.Validate(_session.Movie.Frames.Count);
            LevelPair.Resolve(next.Checkpoints, MapLevels);
            Options=next;_verified=false;
            Result=new SearchResult{Status="Checkpoints changed",Message="Run a new search for this ordered route.",CheckpointCount=new CheckpointRoute(next).Count};
        }
        public void AppendCheckpoint(float x,float y,float radius)
        {
            var points = Options.Checkpoints.ToList();
            points.Insert(LevelPair.InsertIndex(points), new SearchCheckpoint { X=x, Y=y, Radius=radius });
            SetCheckpoints(points.ToArray());
        }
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
        private double _nextPoll, _resultReadDeadline;
        private bool _trackingResources;
        private AbilityResources _resources;
        private string _policyFailure;
        private bool _useEngine;
        private string _engineHostError;
        private EngineHostPackage _portableHost;
        private Task<string> _setup;
        private CancellationTokenSource _setupCancellation;
        private bool _portableReady, _setupCancelled;
        private readonly BeamGpuCompatibility _gpu = new BeamGpuCompatibility();
        public SearchOptions Options { get; private set; } = new SearchOptions { AutomaticFrames = true };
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
        public int ImprovementSeconds { get; private set; } = 30;
        public bool AvoidCrossings { get; private set; }
        public string LayoutDirectory { get; }
        public string LayoutMap => CheckpointLayout.Identity(_session.RunStartSetup, _session.Movie?.Scene);
        public void LoadLayout(string map, SearchOptions layout)
        {
            if (Busy || _session.SearchPreview || !_session.Frozen || !_session.Active)
                throw new InvalidOperationException("Pause the TAS and finish the active preview before loading a checkpoint map.");
            _session.Adapter.ValidateLoadedMap(_session.RunStartSetup, true);
            var next = CheckpointLayout.Capture(map, layout).Apply(LayoutMap, Options);
            LevelPair.Resolve(next.Checkpoints, MapLevels);
            Options = next;
            _verified = false;
            Result = new SearchResult { Status = "Checkpoint map loaded", CheckpointCount = next.Checkpoints.Length,
                Message = "Start a new search to use these checkpoints and forbidden zones." };
        }
        public bool ImprovingRoute => Job?.ImproveRoute == true && Result.JobId == Job.Id;
        public bool GpuSupported => _gpu.Supported;
        public bool GpuSearchSupported => _gpu.SearchSupported;
        internal bool GpuCheckPending => _gpu.Pending;
        public string GpuCompatibility => _gpu.Status;
        internal string WorkerPath { get; set; }
        internal string EngineWorkerPath { get; set; }
        public PathFinderController(TasSession session, string root)
        {
            _session = session; _root = Path.Combine(root, "search");
            LayoutDirectory = Path.Combine(root, "checkpoint-maps");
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
            if (LevelPair.Linked(Options.Checkpoints)) throw new InvalidOperationException("Unlink the level before moving the finish.");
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
                if (options.GpuSearch && !GpuSearchSupported) throw new InvalidOperationException("GPU Search. " + GpuCompatibility);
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
            var previousResult = Result;
            try { StartPrepared(); }
            catch (Exception error)
            {
                // A direct capture runs in the Start command, outside Tick's error handling.
                if (!ReferenceEquals(previousResult, Result)) ReportError(error);
                throw;
            }
        }

        public void Improve(string jobId, int index, SearchOptions settings, int? seconds = null, bool avoidCrossings = false)
        {
            int budget = seconds ?? settings.Seconds;
            if (budget < 1 || budget > 86400) throw new ArgumentException("Use 1 to 86400 seconds for Improve Run.");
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
            options.MaintainMomentum = settings.MaintainMomentum;
            options.TryPauslifts = settings.TryPauslifts && (options.Abilities & SearchAbilities.Dash) != 0;
            if (!options.TryPauslifts && inputs.Any(input => ((input.Held | input.Press) & Buttons.Menu) != 0))
                throw new InvalidOperationException("Keep Try Pauslifts enabled to improve a route that uses Menu.");
            if (options.TryPauslifts && (_session.RunStartSetup?.VmanMode ?? 0) != 0)
                throw new InvalidOperationException("Pause exits VMAN. Try Pauslifts is unavailable in this mode.");
            options.Workers = settings.Workers;
            options.GpuAssist = settings.GpuAssist;
            options.GpuSearch = settings.GpuSearch;
            options.GpuBatchSize = settings.GpuBatchSize;
            options.ExperimentalWorkStealing = settings.ExperimentalWorkStealing;
            options.ExtraWallclipTime = settings.ExtraWallclipTime;
            var requested = settings.Copy();
            requested.Seconds = options.Seconds;
            if (SearchFiles.Hash(options) != SearchFiles.Hash(requested))
                throw new InvalidOperationException("Restore the original start, route, limits, and movement options to improve this result.");
            if (options.GpuAssist && !GpuSupported) throw new InvalidOperationException("GPU Assist. " + GpuCompatibility);
            if (options.GpuSearch && !GpuSearchSupported) throw new InvalidOperationException("GPU Search. " + GpuCompatibility);
            options.Seed = unchecked(options.Seed + 7919);

            // Reuse the same paused world and seed the new search with the selected inputs.
            var job = Job.CopyForSearch();
            job.Id = Guid.NewGuid().ToString("N"); job.Options = options.Copy();
            job.SeedInputs = (FrameInput[])inputs.Clone(); job.ImproveRoute = true;
            job.AvoidCrossings = avoidCrossings;
            string directory = Path.Combine(_root, job.Id);
            Directory.CreateDirectory(directory);
            File.Copy(Path.Combine(_directory, "original.tas.json"), Path.Combine(directory, "original.tas.json"));
            if (job.Simulator == EngineSearchSpec.Backend)
            {
                string capture = Path.Combine(directory, "engine"); Directory.CreateDirectory(capture);
                foreach (string file in new[] { "native.trace.json", "start.json", "world.json", "animation.json" })
                    File.Copy(Path.Combine(_directory, "engine", file), Path.Combine(capture, file));
            }
            // Only the worker gets the one-off time budget. Keep the author's
            // setup intact for another pass, verification or a fresh search.
            var pass = job.CopyForSearch();
            pass.Options.Seconds = budget;
            var worker = StartWorker(pass, directory);
            ImprovementSeconds = budget;
            AvoidCrossings = avoidCrossings;
            Job = job; Options = options; _directory = directory; _worker = worker; _nextPoll = _resultReadDeadline = 0;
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
            _useEngine=!string.IsNullOrEmpty(EngineWorkerPath) && (_session.Adapter as object) is IEngineSearchCapture;
            LevelPair.ValidateRoute(Options.Checkpoints);
            if (LevelPair.Linked(Options.Checkpoints) && !_useEngine)
                throw new InvalidOperationException("Level triggers require the game-code simulator.");
            if (Options.Mode=="wave" && !_useEngine) throw new InvalidOperationException("Wave search requires the prepared local game-code host. Chain and beam remain available.");
            if (Options.TryWallclips && !_useEngine) throw new InvalidOperationException("Wallclip trials require the game-code simulator.");
            if (Options.TryPauslifts && (!_useEngine || (_session.RunStartSetup?.VmanMode ?? 0) != 0))
                throw new InvalidOperationException("Try Pauslifts requires the game-code simulator and a non-VMAN run.");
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
                Message = "Preparing frame " + Options.StartFrame + ". Existing inputs are kept until you accept a verified result." };
            // The paused game owns the start state. Only seek when the author
            // explicitly selected an earlier frame. Never rebuild a second
            // copy of the input history in each external worker.
            if (_session.Cursor == Options.StartFrame) Launch();
            else
            {
                _session.PrepareSearchStart(_source, Options.StartFrame);
                _preparing = true;
            }
        }
        private void Launch()
        {
            _preparing = false;
            ResultMapKey = _session.Adapter.LoadedMapKey;
            if(_useEngine)
            {
                if (!_session.Frozen || _session.Cursor != Options.StartFrame)
                    throw new InvalidOperationException("The TAS moved before the search snapshot was captured.");
                ((IEngineSearchCapture)(object)_session.Adapter).CaptureEngineStart(_session, Job, Path.Combine(_directory, "engine"));
                if ((_session.Adapter as object) is ISearchMapCapture map)
                    Job.Geometry = map.CaptureSearchMap(_session);
            }
            else _session.Adapter.CaptureSearch(_session, Job);
            PublishMap(Job.Geometry);
            Job.CourseObjectId = LevelPair.Resolve(Job.Options.Checkpoints, MapLevels)?.ComponentId ?? 0;
            _worker = StartWorker(Job, _directory);
            Result.Simulator=Job.Simulator; Result.Status = "Searching"; Result.Message = "External exploratory simulation running. The game remains paused."; _nextPoll = _resultReadDeadline = 0;
        }
        private Process StartWorker(SearchJob job, string directory)
        {
            if (job.CourseObjectId != 0) job.Version = 3;
            else if (job.Options.ForbiddenZones.Length != 0) job.Version = 2;
            job.Validate();
            string path = Path.Combine(directory, "job.json"); SearchFiles.Write(path, job);
            bool engine = job.Simulator == EngineSearchSpec.Backend;
            string worker = engine ? EngineWorkerPath : WorkerPath;
            var info = new ProcessStartInfo { FileName = worker, Arguments = (engine ? "solve " : "") + "\"" + path + "\"",
                WorkingDirectory = Path.GetDirectoryName(worker), UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
            return Process.Start(info) ?? throw new InvalidOperationException("The external solver did not start.");
        }
        public void ObserveLevelFinish(int componentId)
        {
            if ((!_verifying && !_replayingRoute) || Job.CourseObjectId == 0 || _session.Cursor < Job.Options.StartFrame) return;
            BindReplayLevel();
            // The trigger fires during physics, before the TAS cursor advances.
            if (componentId == _replayCourse) _finishCursor = _session.Cursor + 1;
        }
        private void BindReplayLevel()
        {
            if (_replayCourse != 0 || Job.CourseObjectId == 0) return;
            var pairs = Levels?.CaptureLevels() ?? Array.Empty<LevelPair>();
            try { _replayCourse = LevelPair.Resolve(Job.Options.Checkpoints, pairs).ComponentId; }
            catch (InvalidOperationException e) { _policyFailure ??= e.Message; _replayCourse = int.MinValue; }
        }
        public void ObserveFrame()
        {
            ObserveForbiddenZones();
            if ((!_verifying && !_replayingRoute) || _session.Cursor < Job.Options.StartFrame || _diagnostics.DeathFrame.HasValue) return;
            var resources = _session.Adapter.SearchResources(Job.Options.DisabledUpgrades);
            int previous = NativeCheckpoints;
            var previousDifference = _diagnostics.FirstDifferenceFrame;
            BindReplayLevel();
            var signal = _finishCursor == _session.Cursor ? CourseSignal.Finished :
                _replayCourse != 0 && Levels?.IsTrackingLevel(_replayCourse) == true ? CourseSignal.Tracking : CourseSignal.Inactive;
            _diagnostics.Observe(_verificationRoute, _session.Cursor, _session.Adapter.SearchWorldPosition(), resources.Alive, signal,
                Job.Options.TryPauslifts && _session.Adapter.Player.pauseMenu?.menuOpen == true);
            if (_verifying)
            {
                Result.CheckpointsReached = NativeCheckpoints;
                if (!resources.Alive) _policyFailure ??= "Rejected: native replay died during the searched section.";
            }
            if (_replayingRoute && (previous != NativeCheckpoints || !resources.Alive || previousDifference != _diagnostics.FirstDifferenceFrame))
                UpdateReplayStatus(false);
        }
        private void UpdateReplayStatus(bool complete)
        {
            RouteReplayStatus = (complete ? "Replay complete. " : "Replaying. ") +
                "Route " + (_replayIndex + 1) + " | In game " + NativeCheckpoints + "/" + _verificationRoute.Count +
                " | Predicted " + Result.Routes[_replayIndex].Checkpoints + "/" + _verificationRoute.Count +
                (_diagnostics.DeathFrame is int death ? " | Died on frame " + death : "") +
                (_diagnostics.FirstDifferenceFrame is int drift ? " | Position differed on frame " + drift : "");
        }
        private void PollWorker(double now)
        {
            _nextPoll = now + .15;
            bool exited = _worker.HasExited;
            if (_workerError.Length == 0)
            {
                string path = Path.Combine(_directory, "result.json");
                SearchResult incoming;
                if (File.Exists(path))
                {
                    try { incoming = SearchFiles.Read<SearchResult>(path); }
                    catch (Exception error) when (SearchFiles.IsFileBusy(error))
                    {
                        // Keep the last snapshot on screen. Never sleep on Unity's main thread.
                        if (_resultReadDeadline == 0) _resultReadDeadline = now + 2;
                        if (now < _resultReadDeadline) return;
                        throw new IOException("Path finder could not read the locked result file. Close other readers of " + path, error);
                    }
                    _resultReadDeadline = 0;
                }
                else SearchFiles.TryReadProgress(Path.Combine(_directory, "progress.json"), out incoming);
                if (incoming != null && incoming.Version == 1 && incoming.JobId == Job.Id &&
                    incoming.MovieHash == _sourceHash && incoming.Simulator == Job.Simulator) Result = incoming;
            }
            if (!exited) return;
            if (_workerError.Length > 0) Result.Finished = true;
            else if (!Result.Finished)
            {
                Result.Finished = true;
                Result.Status = "Worker failed";
                Result.Message = "The external worker exited without a valid final result. See search/" + Job.Id + ".";
            }
            _worker.Dispose(); _worker = null;
        }

        public void Tick(double now)
        {
            try
            {
                if ((_verifying || _replayingRoute) && _session.Mode == SessionMode.Playback && _session.Cursor == Job.Options.StartFrame)
                    ObserveFrame();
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
                    if (_session.Frozen && _session.Cursor == Options.StartFrame && !_session.WaitingForLoad && _session.Mode != SessionMode.Warmup) Launch();
                }
                if (_worker != null && now >= _nextPoll) PollWorker(now);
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
                        UpdateReplayStatus(true);
                        SearchFiles.Write(Path.Combine(_directory, "replay-" + (_replayIndex + 1) + ".json"), new {
                            JobId = Job.Id, Job.Options.StartFrame, Route = _replayIndex + 1,
                            PredictedCheckpoints = Result.Routes[_replayIndex].Checkpoints, CheckpointCount = _verificationRoute.Count,
                            Diagnostics = _diagnostics, RouteReplayStatus });
                    }
                }
                if (_verifying)
                {
                    if (_session.Mode == SessionMode.Desync || !_session.Active || _session.Mode == SessionMode.Stopping)
                    { _verifying = false; Result.Verification = "Rejected"; Result.Message = _session.Status; }
                    else if (_session.Mode == SessionMode.Complete && _session.Frozen)
                    {
                        var at = _session.Adapter.SearchWorldPosition();
                        var last=_verificationRoute[_verificationRoute.Count-1];
                        double dx = at.X - last.X, dy = at.Y - last.Y;
                        ObserveResources();
                        bool finish = last.Gate != null ? _finishCursor == _session.Cursor : dx * dx + dy * dy <= last.Radius*last.Radius;
                        if (Job.Options.TryPauslifts && _session.Adapter.Player.pauseMenu?.menuOpen == true)
                            _policyFailure ??= "Rejected because the in-game menu was left open.";
                        _verified = _policyFailure == null && NativeCheckpoints==_verificationRoute.Count && finish;
                        _verifying = false; Result.Verification = _verified ? "Goal verified in game" : "Rejected";
                        Result.Message = _verified ? "Native replay visited every checkpoint in order and reached the finish. Accept result stages a replacement from frame " + Options.StartFrame + ". Save edits applies it." :
                            _policyFailure ?? "The native replay did not visit every checkpoint in order and finish alive ("+NativeCheckpoints+" / "+_verificationRoute.Count+"). Keep the original TAS and adjust the simulation/search.";
                        if (_verified && Result.ImprovementBaselineFrames > Result.Inputs.Length)
                            Result.Verification = "Faster route verified in game";
                        if (!_verified)
                        {
                            if (_diagnostics.DeathFrame is int death) Result.Message += " Death on frame " + death + ".";
                            if (_diagnostics.FirstDifferenceFrame is int drift) Result.Message += " Position first differed on frame " + drift + ".";
                        }
                        SearchFiles.Write(Path.Combine(_directory, "verification.json"), new { Passed = _verified, At = at, CheckpointsReached=NativeCheckpoints, CheckpointCount=_verificationRoute.Count,Job.Options.GoalX, Job.Options.GoalY, Job.Options.GoalRadius,
                            StartFrame = Options.StartFrame, Diagnostics = _diagnostics, Result.Message,
                            Scope = "Native goal reachability; experimental simulator parity is not certified." });
                    }
                }
            }
            catch (Exception error) { ReportError(error); }
        }
        private void ReportError(Exception error)
        {
            if (_worker != null) _workerError = error.Message;
            Cancel(); Result.Status = "Error"; Result.Message = error.Message;
            try
            {
                if (_directory != null && Directory.Exists(_directory))
                    SearchFiles.Write(Path.Combine(_directory, "controller-error.json"), new { Error = error.ToString() });
            }
            catch { }
        }
        public void Verify()
        {
            if (Busy || _session.SearchPreview || Result.Inputs.Length == 0 || Job == null) throw new InvalidOperationException("Wait for a candidate and finish the previous preview before verifying it.");
            CheckSource();
            if (SearchFiles.Hash(Options) != SearchFiles.Hash(Job.Options)) throw new InvalidOperationException("Search options changed. Run a new search.");
            ValidateInputs(Result.Inputs);
            _trackingResources = false; _policyFailure = null; _verificationPosition = null;
            _diagnostics = new VerificationDiagnostics(Job.Options.StartFrame, Result.Inputs.Length, Result.Path);
            _verificationRoute=new CheckpointRoute(Job.Options);
            _replayCourse = 0; _finishCursor = -1;
            var candidate = Candidate(Result.Inputs);
            _session.PlaySearchCandidate(candidate, verify: true);
            _previewMovie = candidate; _verifying = true; _verified = false; RouteReplayStatus = "";
            Result.NativeProgress = true;
            Result.CheckpointsReached = 0;
            Result.CheckpointCount = _verificationRoute.Count;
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
            _replayIndex = index;
            _verificationRoute = new CheckpointRoute(Job.Options);
            _replayCourse = 0; _finishCursor = -1;
            var route = Result.Routes[index];
            _diagnostics = new VerificationDiagnostics(Job.Options.StartFrame, inputs.Length, route.Winner ? Result.Path : route.Path);
            _previewMovie = candidate; _replayingRoute = true; _verified = false;
            Result.Verification = "Unverified";
            UpdateReplayStatus(false);
        }

        private void ValidateInputs(FrameInput[] inputs)
        {
            var options = Job.Options;
            if (inputs.Length > options.FrameLimit) throw new InvalidOperationException("Candidate exceeds the configured horizon.");
            Buttons allowed = ((options.Abilities & SearchAbilities.Jump) != 0 ? Buttons.Jump : 0) |
                ((options.Abilities & SearchAbilities.Dash) != 0 ? Buttons.Dash : 0);
            if (options.TryPauslifts && (_session.RunStartSetup?.VmanMode ?? 0) == 0) allowed |= Buttons.Menu;
            if (options.TryPauslifts && !PausliftPolicy.Balanced(inputs, Job.Start.Previous))
                throw new InvalidOperationException("This route leaves the pause menu open. Select a route that resumes gameplay.");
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
