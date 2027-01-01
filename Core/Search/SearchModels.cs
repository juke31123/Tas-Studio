using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Igtap.Tas.Core.Search
{
    [Flags] public enum SearchAbilities { None = 0, Jump = 1, AirJump = 2, Dash = 4, WallJump = 8 }
    [Flags]
    public enum SearchUpgrades
    {
        None = 0, OmniDash = 1, BlockSwap = 2, RefillOrbs = 4, Zippers = 8,
        Selectable = OmniDash | BlockSwap | RefillOrbs | Zippers
    }

    public struct SearchUnlocks
    {
        public SearchAbilities Abilities;
        public SearchUpgrades Upgrades;
        public int MaxDashes, MaxAirJumps;
        public bool Light, Teleporters;
    }

    public sealed class SearchOptions
    {
        public const string WallclipPolicy = "wallclip";
        public int StartFrame, Horizon = 180, Seconds = 30, Workers = 2, Seed = 12345;
        public int BeamWidth = 128, ChunkFrames = 1;
        public SearchAbilities Abilities = SearchAbilities.Jump | SearchAbilities.AirJump | SearchAbilities.Dash | SearchAbilities.WallJump;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public SearchUpgrades DisabledUpgrades;
        public float GoalX, GoalY, GoalRadius = 24;
        public bool GoalSet;
        public bool ExperimentalWorkStealing;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool GpuAssist;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool GpuSearch;
        public int GpuBatchSize = 16384;
        public bool ShouldSerializeGpuBatchSize() => GpuSearch;
        public bool UseFrameTarget,SecondsPerCheckpoint,UseCheckpointLookahead;
        // Old jobs and explicit CLI jobs retain their manual frame limits.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool AutomaticFrames;
        [JsonIgnore] public bool UseAutomaticFrames => AutomaticFrames && Mode != "chain";
        [JsonIgnore] internal int SectionFramesLeft = 20000;
        public int FrameAllowance=1000,CheckpointLookaheadFrames=60;
        public int CheckpointArrivals = 1;
        // Hard safety boundary used for import, replay, and verification. Workers
        // keep the changing search depth separate from these hashed settings.
        [JsonIgnore] public int FrameLimit => UseAutomaticFrames
            ? Math.Min(SectionFramesLeft, Movie.MaxFrames - StartFrame)
            : Horizon + (UseFrameTarget ? FrameAllowance : 0);
        public SearchCheckpoint[] Checkpoints=Array.Empty<SearchCheckpoint>();
        public const int MaxForbiddenZones = 64;
        public ForbiddenZone[] ForbiddenZones = Array.Empty<ForbiddenZone>();
        public bool ShouldSerializeForbiddenZones() => ForbiddenZones?.Length > 0;
        public string GlitchPolicy = "none";
        // Jobs written before this option behave like the default-on checkbox.
        public bool MaintainMomentum = true;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool TryPauslifts;
        [JsonIgnore] public bool TryWallclips => GlitchPolicy == WallclipPolicy;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool ExtraWallclipTime;
        [JsonIgnore] internal bool UseWallclipTime => TryWallclips && ExtraWallclipTime;
        public bool ShouldSerializeExtraWallclipTime() => UseWallclipTime;
        public string Mode = "beam", Chain = "R:1-30; R+J:1-6; R:1-40";
        public void Validate(int frames)
        {
            if (StartFrame < 0 || StartFrame > frames) throw new ArgumentException("Start frame must be within the recorded TAS.");
            if(Horizon<1||Horizon>20000||FrameAllowance<0||FrameAllowance>20000||FrameLimit<1||FrameLimit>20000||FrameLimit>Movie.MaxFrames-StartFrame)
                throw new ArgumentException("Use 1-20000 frames. In target mode, target + extra frames must not exceed 20000 or the remaining TAS capacity.");
            if (Seconds < 1 || Seconds > 86400 || Workers < 1 || Workers > 32 ||
                BeamWidth < 1 || BeamWidth > 4096 || ChunkFrames < 1 || ChunkFrames > 30) throw new ArgumentException("Invalid search budget.");
            if(Checkpoints==null || Checkpoints.Length>64)throw new ArgumentException("Use at most 64 checkpoints.");
            foreach(var checkpoint in Checkpoints)checkpoint?.Validate();
            if(Array.Exists(Checkpoints,p=>p==null))throw new ArgumentException("A checkpoint is missing.");
            ValidateForbiddenZones();
            if (Checkpoints.Length==0 && (!GoalSet || !Movie.Finite(GoalX) || !Movie.Finite(GoalY) || !Movie.Finite(GoalRadius) || GoalRadius < 1 || GoalRadius > 1000))
                throw new ArgumentException("Set a finite goal with a radius between 1 and 1000.");
            if (((int)Abilities & ~15) != 0) throw new ArgumentException("Unknown search ability.");
            if (GlitchPolicy != "none" && !TryWallclips) throw new NotSupportedException("Unknown search technique.");
            if ((DisabledUpgrades & ~SearchUpgrades.Selectable) != 0) throw new ArgumentException("Unknown search upgrade restriction.");
            if (Mode != "beam" && Mode != "chain" && Mode != "wave") throw new ArgumentException("Unknown search mode.");
            if (TryWallclips && (Mode == "chain" || (Abilities & SearchAbilities.Jump) == 0))
                throw new ArgumentException("Wallclip trials need Jump enabled and Beam or Wave search.");
            if (TryPauslifts && (Mode == "chain" || (Abilities & SearchAbilities.Dash) == 0))
                throw new ArgumentException("Try Pauslifts requires Dash and Beam or Wave search.");
            if (GpuAssist && Mode != "beam") throw new ArgumentException("GPU Assist is available for Beam search.");
            if (GpuSearch && (!GpuAssist || (GpuBatchSize != 16384 && GpuBatchSize != 32768 && GpuBatchSize != 65536)))
                throw new ArgumentException("GPU Search requires Beam GPU acceleration and a batch of 16384, 32768 or 65536.");
            if(CheckpointLookaheadFrames<1||CheckpointLookaheadFrames>20000)throw new ArgumentException("Lookahead must be 1-20000 frames.");
            if (CheckpointArrivals < 1 || CheckpointArrivals > 8) throw new ArgumentException("Keep 1-8 arrivals per checkpoint.");
            if(UseCheckpointLookahead&&!SecondsPerCheckpoint)throw new ArgumentException("Checkpoint lookahead requires per-checkpoint time budgets.");
            if (Mode == "chain") InputChain.Parse(Chain, Abilities, FrameLimit);
        }
        internal void ValidateForbiddenZones()
        {
            if (ForbiddenZones == null || ForbiddenZones.Length > MaxForbiddenZones)
                throw new ArgumentException("Use at most " + MaxForbiddenZones + " forbidden zones.");
            foreach (var zone in ForbiddenZones) zone.Validate();
        }

        public SearchOptions Copy()
        {
            var copy = (SearchOptions)MemberwiseClone();
            copy.Checkpoints = Checkpoints == null ? null : Array.ConvertAll(Checkpoints, p => p?.Copy());
            copy.ForbiddenZones = ForbiddenZones?.Length == 0 ? Array.Empty<ForbiddenZone>() : (ForbiddenZone[])ForbiddenZones?.Clone();
            return copy;
        }
    }
    public sealed class SearchBody
    {
        public string Id = "", Kind = "solid";
        // The map displays the start pose. Static-only workers must still
        // stop here because the live body is owned by the game-code worker.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool PhysicsBox;
        // Zero retains the ordinary solid behavior of older captures.
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool BlocksGroundRay;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool IgnoreGroundRay;
        public float MinX, MinY, MaxX, MaxY;
        public MotionVector[] Vertices = Array.Empty<MotionVector>();
        public float Radius;
        public bool Contains(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
    }
    public sealed class SearchState
    {
        public PlayerMotion Player = new PlayerMotion();
        public FrameInput Previous;
        public double Phase, Time;
        public long Pus;
        public float Scale = 1, FreezeRemaining;
        public int WallJumps, Checkpoint;
        [JsonIgnore] public CourseSignal Course;
        [JsonIgnore] public bool MenuOpen;
        [JsonIgnore] public int BoxKey;
        [JsonIgnore] public float HorizontalTarget;
        [JsonIgnore] public object BackendState;
        public SearchState Copy() => new SearchState { Player = Player.Copy(), Previous = Previous, Phase = Phase, Time = Time,
            Pus = Pus, Scale = Scale, FreezeRemaining = FreezeRemaining, WallJumps = WallJumps, Checkpoint=Checkpoint, Course=Course, MenuOpen=MenuOpen, BoxKey=BoxKey, HorizontalTarget=HorizontalTarget, BackendState = BackendState };
    }
    public sealed class SearchJob
    {
        public const string Backend = "static-platform-experimental-v1";
        public int Version = 1, Fps;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public int CourseObjectId;
        public string Id = Guid.NewGuid().ToString("N"), MovieHash = "", PrefixHash = "", GameHash = "", Scene = "";
        public string Simulator = Backend;
        public string CustomMapId="",CustomMapName="",CustomMapHash="";
        public EngineSearchSpec Engine;
        public SearchOptions Options = new SearchOptions();
        public SearchState Start = new SearchState();
        public MovementParameters Parameters = new MovementParameters();
        public float HalfWidth, HalfHeight, OffsetX, OffsetY;
        public int MaxDashes = 1, MaxAirJumps = 1;
        public bool WallJumpUnlocked, OmniDashUnlocked;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public SearchUnlocks? StartingUnlocks;
        public SearchBody[] Geometry = Array.Empty<SearchBody>();
        public string[] Coverage = Array.Empty<string>();
        public FrameInput[] SeedInputs = Array.Empty<FrameInput>();
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool ImproveRoute;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool AvoidCrossings;
        [JsonIgnore] internal IReadOnlyList<FrameInput[]> CrossingSeeds;
        [JsonIgnore] public CheckpointSearchObjective Objective;
        [JsonIgnore] internal SearchRoutes Routes;
        [JsonIgnore] internal bool CollectArrivals;
        [JsonIgnore] internal GeometryGuide Guide;
        [JsonIgnore] internal WallclipTimeBudget WallclipTime;
        [JsonIgnore] internal long PausliftTrials;
        public SearchJob CopyForSearch(){var copy=(SearchJob)MemberwiseClone();copy.Options=Options.Copy();copy.Start=Start.Copy();return copy;}
        public void Validate()
        {
            if(!string.IsNullOrEmpty(CustomMapId))
            {
                CustomMapCatalog.ValidateId(CustomMapId);
                if(CustomMapHash==null||CustomMapHash.Length!=64||Array.Exists(CustomMapHash.ToCharArray(),c=>!Uri.IsHexDigit(c)))throw new InvalidDataException("Missing custom-map capture identity.");
            }
            if ((Version < 1 || Version > 3) || (Simulator != Backend && Simulator != EngineSearchSpec.Backend) || string.IsNullOrEmpty(Id) || Options == null || Start?.Player == null || Parameters == null || Geometry == null || Geometry.Length > 200000)
                throw new InvalidDataException("Unsupported/incomplete search job.");
            if (Simulator == EngineSearchSpec.Backend) (Engine ?? throw new InvalidDataException("Missing game-code capture.")).Validate();
            else if (Engine != null) throw new InvalidDataException("Engine capture supplied to a static search.");
            if (Options.TryWallclips && Simulator != EngineSearchSpec.Backend)
                throw new NotSupportedException("Wallclip trials require the game-code simulator.");
            if (Options.TryPauslifts && Simulator != EngineSearchSpec.Backend)
                throw new NotSupportedException("Try Pauslifts requires the game-code simulator.");
            Options.Validate(Options.StartFrame);
            if (Objective == null)
            {
                LevelPair.ValidateRoute(Options.Checkpoints);
                if (LevelPair.Linked(Options.Checkpoints) != (CourseObjectId != 0))
                    throw new InvalidDataException("Level triggers must be bound to the captured course.");
            }
            if (CourseObjectId != 0 && (Version != 3 || Simulator != EngineSearchSpec.Backend))
                throw new NotSupportedException("Level triggers require the updated game-code simulator.");
            if (ImproveRoute && (Options.Mode == "chain" || SeedInputs == null || SeedInputs.Length == 0 || SeedInputs.Length > Options.FrameLimit))
                throw new InvalidDataException("Route improvement needs a seed within the frame limit and Beam or Wave search.");
            if(Options.Mode=="wave" && Simulator!=EngineSearchSpec.Backend) throw new NotSupportedException("Wave search requires the prepared game-code host.");
            if (Array.IndexOf(new[] { 30, 50, 60, 100, 120, 144, 165, 244, 280 }, Fps) < 0 ||
                !Movie.Finite(HalfWidth) || !Movie.Finite(HalfHeight) || HalfWidth <= 0 || HalfHeight <= 0 || HalfWidth > 1000 || HalfHeight > 1000 ||
                double.IsNaN(Start.Phase) || Start.Phase < 0 || Start.Phase >= .02 || !Movie.Finite(Start.Player.Position.X) || !Movie.Finite(Start.Player.Position.Y))
                throw new InvalidDataException("Invalid search clock or player shape.");
            if (Array.Exists(Options.ForbiddenZones, zone => zone.Contains(Start.Player.Position)))
                throw new InvalidDataException("The selected start frame is inside a forbidden zone.");
            foreach (var shape in Geometry)
                if (shape == null || !Movie.Finite(shape.MinX) || !Movie.Finite(shape.MinY) || !Movie.Finite(shape.MaxX) || !Movie.Finite(shape.MaxY) ||
                    shape.MaxX <= shape.MinX || shape.MaxY <= shape.MinY || (shape.Kind != "solid" && shape.Kind != "hazard" && shape.Kind != "unsupported"))
                    throw new InvalidDataException("Invalid exported geometry: " + (shape?.Id ?? "missing"));
            foreach (var shape in Geometry)
                if (shape.Vertices == null || shape.Vertices.Length > 64 || shape.Vertices.Length > 0 && shape.Vertices.Length < 3 ||
                    !Movie.Finite(shape.Radius) || shape.Radius < 0 || Array.Exists(shape.Vertices, v => !Movie.Finite(v.X) || !Movie.Finite(v.Y)))
                    throw new InvalidDataException("Invalid collider vertices.");
        }
    }
    public struct AbilityResources
    {
        public int AirJumps, Dashes, WallJumps;
        public bool Alive;
        public bool VerticalDash;
        public bool? BlueBlocksActive;

        public string DisabledUse(AbilityResources previous, SearchOptions options)
        {
            if ((options.Abilities & SearchAbilities.AirJump) == 0 && AirJumps < previous.AirJumps)
                return "The route used a disabled air jump.";
            if ((options.Abilities & SearchAbilities.WallJump) == 0 && WallJumps >= 0 && WallJumps < previous.WallJumps)
                return "Wall jump is disabled for this search.";
            if ((options.Abilities & SearchAbilities.Dash) == 0 && Dashes < previous.Dashes)
                return "Dash is disabled for this search.";
            if ((options.DisabledUpgrades & SearchUpgrades.OmniDash) != 0 && VerticalDash &&
                (!previous.VerticalDash || Dashes < previous.Dashes))
                return "Omni dash is disabled for this search.";
            if ((options.DisabledUpgrades & SearchUpgrades.BlockSwap) != 0 &&
                BlueBlocksActive.HasValue && previous.BlueBlocksActive.HasValue && BlueBlocksActive != previous.BlueBlocksActive)
                return "Block swap is disabled for this search.";
            return null;
        }
    }
    // Both verification and watch-only replay report actual checkpoint progress.
    // A predicted path is diagnostic only and never grants checkpoint credit.
    internal sealed class VerificationDiagnostics
    {
        private readonly MotionVector[] _path;
        private readonly int _start, _length;
        public int CheckpointsReached { get; private set; }
        public int? DeathFrame, FirstDifferenceFrame;
        public MotionVector? Predicted, Actual;

        public VerificationDiagnostics(int start, int length, MotionVector[] path)
        {
            _start = start;
            _length = length;
            // The map downsamples long partial paths. Only compare full frame data.
            if (path?.Length == length + 1) _path = path;
        }

        public void Observe(CheckpointRoute route, int cursor, MotionVector at, bool alive, CourseSignal course = CourseSignal.Inactive, bool menuOpen = false)
        {
            int count = cursor - _start;
            if (count < 0 || count > _length || DeathFrame.HasValue) return;
            if (alive) CheckpointsReached = route.Advance(CheckpointsReached, at, course, menuOpen);
            else DeathFrame = Math.Max(_start, cursor - 1);
            // Path[0] is the paused snapshot. A native replay can still have
            // a pending transform sync at that boundary. Compare completed inputs.
            if (count == 0 || FirstDifferenceFrame.HasValue || _path == null) return;
            var predicted = _path[count];
            // Ignore small float rounding differences at large world coordinates.
            if (Math.Abs(predicted.X - at.X) <= .01f && Math.Abs(predicted.Y - at.Y) <= .01f) return;
            FirstDifferenceFrame = cursor - 1;
            Predicted = predicted;
            Actual = at;
        }
    }

    public sealed class SearchResult
    {
        public int Version = 1;
        public string JobId = "", MovieHash = "", Simulator = SearchJob.Backend;
        public string Status = "Ready", Message = "", Verification = "Unverified";
        public string Algorithm = "";
        public long ArchiveCells, Splices, PlateauDrifts, StateHits, StateReplays;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public long WaveTiesBehind, WaveShifts;
        public long ReplayFrames, Refinements, CacheBytes;
        public long StolenTasks, WorkerTasks;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public long GpuRollouts, GpuProposals;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public long WallclipTrials;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)] public long PausliftTrials;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int WallclipExtraSeconds, StageWallclipExtraSeconds;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public string GpuStatus;
        public string Scheduling = "affinity";
        public long Evaluated, SimulatedFrames, Pus, Unsupported, Reached;
        public long ChainCombinations;
        public int Depth, BestFrames = -1;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int EstimatedFrames, ActiveFrameLimit, FrameExpansions;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int ImprovementBaselineFrames;
        [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
        public int? SelectedCrossings, ResultCrossings;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public int CrossingEdits;
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Ignore)]
        public bool CrossingScanLimited;
        public int CheckpointsReached, CheckpointCount;
        // Set only by the game as it verifies a complete route.
        [JsonIgnore] public bool NativeProgress;
        public int ActiveCheckpoint,CommittedFrames,StageBestFrames=-1;
        public double StageSeconds,BestScore=double.MaxValue,LookaheadDistance=double.MaxValue;
        public long LookaheadSimulatedFrames;
        public double Seconds, NearestDistance = double.MaxValue;
        public FrameInput[] Inputs = Array.Empty<FrameInput>();
        public MotionVector[] Path = Array.Empty<MotionVector>();
        public SearchRoutePreview[] Routes = Array.Empty<SearchRoutePreview>();
        public bool Finished;
        public string[] BlockedExamples = Array.Empty<string>();
        internal FrameInput[] RouteInputs(int index)
        {
            if (index < 0 || index >= Routes.Length || Routes[index] == null) return null;
            return Routes[index].Winner ? Inputs : Routes[index].Inputs;
        }
        public SearchResult Copy() => (SearchResult)MemberwiseClone();
    }
    public static class SearchFiles
    {
        public static readonly JsonSerializerSettings Settings = new JsonSerializerSettings { TypeNameHandling = TypeNameHandling.None,
            MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 48, FloatParseHandling = FloatParseHandling.Double,
            DateParseHandling=DateParseHandling.None,Converters={new MovieJson()} };
        private static readonly JsonSerializerSettings HashSettings=new JsonSerializerSettings{TypeNameHandling=TypeNameHandling.None,
            MissingMemberHandling=MissingMemberHandling.Error,MaxDepth=48,FloatParseHandling=FloatParseHandling.Double,Converters={new CanonicalDictionaryJson()}};
        public static string Hash(object value)
        {
            using var sha = SHA256.Create();
            using var stream=new CryptoStream(Stream.Null,sha,CryptoStreamMode.Write);
            using var text=new StreamWriter(stream,new UTF8Encoding(false),16384,true);
            using var json=new JsonTextWriter(text){CloseOutput=false};
            JsonSerializer.Create(HashSettings).Serialize(json,value);json.Flush();text.Flush();stream.FlushFinalBlock();
            return Convert.ToBase64String(sha.Hash);
        }
        public static string PrefixHash(Movie movie, int frame)
        {
            var prefix = movie.CopyForEdit(); prefix.Frames.RemoveRange(frame, prefix.Frames.Count - frame);
            return Hash(prefix);
        }
        public static void WriteProgress(string path,SearchResult result)
        {
            var sample=result.Copy();
            if(!sample.Finished){sample.Inputs=Array.Empty<FrameInput>();sample.Path=Array.Empty<MotionVector>();}
            // Progress is replaceable telemetry. A locked report must not
            // abort a checkpoint or consume any of the search's time budget.
            try { Write(path, sample, false); }
            catch (Exception error) when (FileUnavailable(error)) { }
        }

        private static bool FileUnavailable(Exception error) =>
            error is IOException || error is UnauthorizedAccessException;

        internal static bool IsFileBusy(Exception error) =>
            error is UnauthorizedAccessException ||
            error is IOException && ((error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33);

        public static void Write(string path, object value, bool durable = true) =>
            WriteAtomic(path, value, durable, retryPublish: false);

        // Only the external workers wait for a locked destination. Serialize
        // the route once and retry the rename, never the simulation.
        public static void WriteResult(string path, SearchResult result) =>
            WriteAtomic(path, result, durable: true, retryPublish: true);

        private static void WriteAtomic(string path, object value, bool durable, bool retryPublish)
        {
            string directory = Path.GetDirectoryName(Path.GetFullPath(path));
            Directory.CreateDirectory(directory);
            // Separate publishers must never truncate or delete each other's staging files.
            string temporary = Path.Combine(directory, Path.GetRandomFileName() + ".tmp");
            var staging = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            bool published = false;
            try
            {
                using (var stream = staging)
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                using (var json = new JsonTextWriter(writer) { CloseOutput = false })
                { JsonSerializer.Create(Settings).Serialize(json, value); json.Flush(); writer.Flush(); stream.Flush(durable); }
                for (int attempt = 0; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
                        published = true;
                        return;
                    }
                    catch (Exception error) when (retryPublish && attempt < 6 && IsFileBusy(error))
                    {
                        System.Threading.Thread.Sleep(20 << attempt);
                    }
                }
            }
            finally
            {
                if (!published)
                {
                    // Cleanup must not mask a serialization or publication failure.
                    try { File.Delete(temporary); }
                    catch (Exception error) when (FileUnavailable(error)) { }
                }
            }
        }
        public static T Read<T>(string path, long maxBytes = 256L * 1024 * 1024)
        {
            if (maxBytes < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > maxBytes) throw new InvalidDataException("Search file exceeds the import limit.");
            using var reader = new StreamReader(stream);
            using var json = new JsonTextReader(reader);
            var serializer=JsonSerializer.Create(Settings); serializer.CheckAdditionalContent=true;
            return serializer.Deserialize<T>(json);
        }
        public static bool TryReadProgress(string path,out SearchResult result)
        {
            if (!File.Exists(path)) { result = null; return false; }
            try{result=Read<SearchResult>(path);return result!=null;}
            catch(Exception error) when (FileUnavailable(error)){result=null;return false;}
            catch(JsonException){result=null;return false;}
        }
        public static bool TryInt(string text, int minimum, int maximum, out int value) =>
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= minimum && value <= maximum;
    }
    public interface ISearchSimulation
    {
        SearchState State { get; }
        void Restore(SearchState snapshot);
        bool Step(FrameInput input, SearchAbilities abilities, out string unsupported);
    }
    internal interface IBoxSearchSimulation
    {
        bool TryBox(float goalX, out BoxOpportunity box);
        float BoxLandingX(int index);
    }
    internal interface IWallclipSearchSimulation
    {
        FrameInput[][] WallclipInputs(int framesRemaining);
    }
    internal interface IPausliftSearchSimulation
    {
        FrameInput[][] PausliftInputs(int framesRemaining, Func<bool> stop);
    }
    // Optional acceleration. Tokens belong to one simulator and must only be
    // captured/restored on its owning worker; they never enter a search job.
    public interface IBranchSearchSimulation : ISearchSimulation
    {
        object CaptureBranch();
        void RestoreBranch(object branch);
        SearchCacheStatistics CacheStatistics { get; }
    }
    public readonly struct SearchCacheStatistics
    {
        public readonly long Hits, Replays, ReplayFrames, Bytes, ReplayPus;
        public SearchCacheStatistics(long hits, long replays, long replayFrames, long bytes, long replayPus = 0)
        { Hits = hits; Replays = replays; ReplayFrames = replayFrames; Bytes = bytes; ReplayPus = replayPus; }
    }
}
