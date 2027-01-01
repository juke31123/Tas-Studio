using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using UnityEngine;

namespace IGTAP.EngineSim
{
    public sealed partial class SimSnapshot
    {
        // Worker-owned native frame/scheduler state; never exported as a route.
        internal StudioSnapshot StudioFrame;
        internal List<InputTick>[] StudioTechniqueTrials;
        internal int NextStudioTechniqueTrial;
    }
    public sealed partial class OfflineSolver
    {
        public readonly ConcurrentQueue<Exception> StudioErrors = new ConcurrentQueue<Exception>();
        public int StudioArchiveCells => System.Threading.Volatile.Read(ref _cells);
        public bool StudioStopped => _stop;
        public long StudioWallclipTrials;
        public long StudioShifts;

        // Wave protects explicit button edges. Movie rows also encode edges
        // through held-state transitions, and Menu must stay paired for lifts.
        private static bool StudioShiftAllowed(List<InputTick> rows, int first, int end, bool earlier)
        {
            int removed = earlier ? first : end - 1;
            if (rows[removed].studioMenu || rows[removed].held != rows[removed - 1].held) return false;
            // Inserting a coast row inside a held Menu would toggle it twice.
            int insert = earlier ? end : first;
            return !rows[insert - 1].studioMenu || !rows[insert].studioMenu;
        }

        public static void CheckStudioWave(Action<bool, string> check)
        {
            // Only row 3 is scored. Rows 2 and 3 share a PU, then row 4 has two.
            var line = new (float x, float y, float, float, float, float)[5];
            for (int i = 1; i < line.Length; i++) line[i].x = (i - 1) * 8;
            var steps = new[] { 0, 0, 1, 1, 3 };
            var times = new[] { -1f, -1f, -1f, 0f, -1f };
            double At(float x, float y = 0)
            {
                var other = ((float, float, float, float, float, float)[])line.Clone();
                other[3] = (x, y, 0, 0, 0, 0);
                return Lead(line, steps, 4, other, steps, times, 4);
            }
            check(At(16) == 0 && At(12) == 0, "A shared PU contributes no artificial lead.");
            check(At(4) == -.5 && At(20) == 1, "Tied routes compare interpolated PU counts.");
            check(At(20, 40) == 0, "A different route outside the comparison radius stays neutral.");
            times[3] = -1;
            check(At(20) == 0, "Untimed rows cannot change the lead.");

            var rows = new List<InputTick> { default, default, default, default };
            bool Allowed(bool earlier) => StudioShiftAllowed(rows, 1, 3, earlier);
            check(Allowed(true) && Allowed(false), "A neutral stretch may shift either way.");
            rows[1] = new InputTick { held = true };
            check(!Allowed(true) && !Allowed(false), "Protect implicit jump press and release rows.");
            rows[1] = new InputTick { studioMenu = true };
            check(!Allowed(true), "A shift cannot erase a Menu press.");
            rows[0] = rows[1];
            check(!Allowed(false), "A coast row cannot split a held Menu action.");
        }
    }
    public sealed partial class Simulation
    {
        private Func<StudioInput, bool> _studioSearchAdvance;
        private Func<bool> _studioSearchStop;
        private StudioSnapshot _studioSearchRoot;
        private int _studioSearchHorizon, _studioSearchFirst, _studioSearchFingerprint;
        private float _studioSearchX, _studioSearchY, _studioSearchRadius;
        private bool _studioSearchExhausted;
        private Func<int,float> _studioSearchRank;
        private Func<int, List<InputTick>[]> _studioTechniqueInputs;
        public Func<int, float> StudioGuideDistance;
        public Func<int> StudioFrameLimit;
        public Func<bool> StudioDiversify;
        public Action<IReadOnlyList<InputTick>, int, int, Vector2, float, bool> StudioSearchTrail;

        public void ConfigureStudioTechniques(Func<int, List<InputTick>[]> inputs) => _studioTechniqueInputs = inputs;
        public List<List<InputTick>> StudioBoxSeeds;

        internal List<InputTick>[] StudioTechniqueRootTrials()
        {
            if (_studioTechniqueInputs == null || _studioSearchStop()) return Array.Empty<List<InputTick>>();
            RestoreStudioState(_studioSearchRoot);
            return _studioTechniqueInputs(_studioSearchHorizon);
        }

        internal List<InputTick> StudioTechniqueTrial(SimSnapshot from, int frame)
        {
            if (_studioTechniqueInputs == null || from.StudioFrame == null || from.Tick != frame ||
                frame + 1 >= _studioSearchHorizon || _studioSearchStop()) return null;
            // An archived state only needs one set of trials. Reusing it should
            // try the next distinct sequence instead of replaying the same one.
            if (from.StudioTechniqueTrials == null)
            {
                RestoreStudioState(from.StudioFrame);
                from.StudioTechniqueTrials = _studioTechniqueInputs(_studioSearchHorizon - frame);
            }
            return from.NextStudioTechniqueTrial == from.StudioTechniqueTrials.Length ? null :
                from.StudioTechniqueTrials[from.NextStudioTechniqueTrial++];
        }

        public void ConfigureStudioOfflineSearch(Func<StudioInput, bool> advance, Func<bool> stop, int horizon, float x, float y, float radius,Func<int,float> rank=null)
        {
            _studioSearchRank=rank;
            _studioSearchAdvance = advance; _studioSearchStop = stop; _studioSearchHorizon = horizon;
            _studioSearchX = x; _studioSearchY = y; _studioSearchRadius = radius;
            _studioSearchFirst = _studioFrame; _studioSearchRoot = CaptureStudioState();
            // Section searches score actual rendered frames, independently of
            // the course timer and the upstream input-hook tick convention.
            TargetCourse = 0;
            TargetFinish = new CaptureRect(new CapturePos(x, y), radius * 2, radius * 2);
        }
        public bool StudioSearchInputsExhausted => _studioSearchAdvance == null ? Engine.InputsExhausted : _studioSearchExhausted;
        // Lead compares physics updates at matching positions. The macro
        // engine's counter does not advance when Studio drives movie frames.
        public int StudioSearchPhysicsTicks => _studioSearchAdvance == null ? (int)Engine.PhysicsTicks : _studioPus - _studioSearchRoot.Pus;
        public float StudioSearchElapsed(courseScript active) => _studioSearchAdvance == null ? Elapsed(active) : (float)(_studioFrame - _studioSearchFirst) / _studioFps;
        // Upstream convergence includes its own scheduler. Until that shortcut
        // includes our native frame scheduler too, disable it rather than merge
        // branches that only happen to share body position and velocity.
        public int StudioSearchFingerprint() => _studioSearchAdvance == null ? Fingerprint() : unchecked(++_studioSearchFingerprint);
        public SimSnapshot StudioSearchCapture(int tick)
        {
            if (_studioSearchAdvance == null) return Capture(tick);
            var state = CaptureStudioState(); state.World.Tick = tick; state.World.StudioFrame = state; return state.World;
        }
        public RunResult StudioSearchRun(IReadOnlyList<InputTick> inputs, SimSnapshot from = null, Func<int, bool> afterTick = null, int extraTicks = 400, Action<int> onStep = null)
        {
            if (_studioSearchAdvance == null) return Run(inputs, from, afterTick, extraTicks, onStep);
            var state = from?.StudioFrame ?? _studioSearchRoot;
            int first = from?.Tick ?? 0;
            if (first >= inputs.Count) { state = _studioSearchRoot; first = 0; }
            RestoreStudioState(state); _studioSearchExhausted = false;
            int stepped = 0, finish = -1;
            string end = "inputs out";
            Vector2 lastPosition = default;
            int reached = StudioHasCheckpoints ? StudioCheckpoint : 0;
            // Sample once per rollout. Other workers can expand the window
            // without changing a replay in progress or resetting its archive.
            int endFrame = Math.Min(inputs.Count, StudioFrameLimit?.Invoke() ?? _studioSearchHorizon);
            if (afterTick?.Invoke(first) != false)
            for (int i = first; i < endFrame; i++)
            {
                if (_studioSearchStop()) { end = "Search stopped"; break; }
                var input = StudioSearchInput(inputs[i], _studioInput);
                if (!_studioSearchAdvance(input)) { end = "Unsupported input or Player death"; break; }
                stepped++; onStep?.Invoke(i + 1);
                var body = Physics.PlayerBody(); var origin = WorldOriginInScene;
                lastPosition = new Vector2(body.px - origin.x, body.py - origin.y);
                reached = StudioHasCheckpoints ? StudioCheckpoint : 0;
                double dx = body.px - origin.x - _studioSearchX, dy = body.py - origin.y - _studioSearchY;
                if (!Player.pauseMenu.menuOpen && (StudioHasCheckpoints?StudioCheckpointsComplete:dx * dx + dy * dy <= _studioSearchRadius * _studioSearchRadius)) { finish = i; break; }
                _studioSearchExhausted = i + 1 >= inputs.Count;
                if (afterTick?.Invoke(i + 1) == false) break;
            }
            float time = finish>=0&&_studioSearchRank!=null?_studioSearchRank(_studioFrame-_studioSearchFirst):StudioSearchElapsed(null);
            if (stepped > 0 && !Player.pauseMenu.menuOpen) StudioSearchTrail?.Invoke(inputs, first + stepped,
                finish >= 0 && !StudioHasCheckpoints ? 1 : reached, lastPosition, time, finish >= 0);
            return new RunResult { Finished = finish >= 0, FinishTick = finish, Time = time,
                PhysicsTicks = StudioSearchPhysicsTicks, Stepped = stepped, EndReason = finish >= 0 ? null : end };
        }
        public static StudioInput StudioSearchInput(InputTick input, StudioInput previous)
        {
            // In this adapter one InputTick is one movie frame. Macro lock,
            // freeze and spring offsets are rejected at the host boundary.
            if(input.reset || input.pause!=0 || input.pauseTick!=0 || input.pauseFrame!=0 || input.dashJump!=0 || input.springDash!=0 || input.lockX.HasValue || input.lockY.HasValue || input.turnX.HasValue || input.turnY.HasValue)
                throw new NotSupportedException("Macro-tick offsets need an explicit movie-frame translation.");
            int held = (input.held ? 1 : 0) | (input.dash ? 4 : 0) | (input.studioMenu ? 32 : 0);
            return new StudioInput { X = input.x, Y = input.y, Held = held, Press = held & ~previous.Held, Release = previous.Held & ~held };
        }
    }
}
