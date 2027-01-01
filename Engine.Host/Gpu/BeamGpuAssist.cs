using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal sealed class BeamGpuAssist : IBeamGpuScreen, IDisposable
{
    private Task<BeamGpuDevice> _setup;
    private BeamGpuDevice _device;
    private readonly BeamGpuDevice.Trial[] _trials =
        new BeamGpuDevice.Trial[BeamGpuDevice.MaxAnchors * BeamGpuDevice.TrialsPerAnchor];
    private volatile string _status;
    private string _fallback = "";
    private readonly VulkanBeamDevice.Plan[] _plans = new VulkanBeamDevice.Plan[VulkanBeamDevice.Finalists];

    internal BeamGpuAssist(SearchJob job)
    {
        _status = job.Options.GpuSearch ? "Preparing GPU Search terrain" : "Preparing GPU Assist";
        _setup = Task.Run<BeamGpuDevice>(() =>
        {
            if (job.Options.GpuSearch)
            {
                try
                {
                    if (string.Equals(Environment.GetEnvironmentVariable("TAS_STUDIO_GPU")?.Trim(), "opencl",
                        StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("OpenCL selected.");
                    return VulkanBeamDevice.Open(BeamTerrain.Build(job), job.Options.GpuBatchSize);
                }
                catch (Exception e) when (BeamGpuDevice.DriverFailure(e))
                {
                    _fallback = "Search unavailable. " + e.Message.Split('\r', '\n')[0] + " GPU Assist | ";
                }
            }
            return BeamGpuDevice.Open();
        });
    }

    public string Status => _status;

    public IReadOnlyList<BeamGpuProposal> Screen(SearchJob job, IReadOnlyList<BeamGpuAnchor> anchors, int seed, out int rollouts)
    {
        rollouts = 0;
        try
        {
            if (_setup?.IsCompleted == true)
            {
                var finished = _setup;
                _setup = null;
                _device = finished.GetAwaiter().GetResult();
                _status = _device is VulkanBeamDevice { IsSearch: true }
                    ? $"GPU Search | {_device.Name} | {VulkanBeamDevice.Generations} x {job.Options.GpuBatchSize:N0}" : _fallback + _device.Name;
            }
            if (_device == null || anchors.Count == 0) return Array.Empty<BeamGpuProposal>();
            var input = new BeamGpuDevice.Anchor[anchors.Count];
            for (int i = 0; i < input.Length; i++)
            {
                var state = anchors[i].State;
                var player = state.Player;
                int previous = ((int)state.Previous.Held & (int)Buttons.Jump) != 0 ? 1 : 0;
                if (state.Previous.Down(Buttons.Dash)) previous |= 2;
                input[i] = new BeamGpuDevice.Anchor {
                    X = player.Position.X, Y = player.Position.Y, Vx = player.Velocity.X, Vy = player.Velocity.Y,
                    TargetX = anchors[i].Goal.X, TargetY = anchors[i].Goal.Y, Radius = anchors[i].Goal.Radius,
                    Phase = (float)state.Phase, Scale = Math.Clamp(state.Scale, .05f, 4f), Frames = anchors[i].Frames,
                    Flags = (player.Grounded ? 1 : 0) | (player.OnWall ? 2 : 0) | (player.FacingRight ? 4 : 0) |
                        (player.JumpBuffered ? 8 : 0) | (player.DashBuffered ? 16 : 0),
                    AirJumps = player.AirJumps, Dashes = player.AirDashes,
                    DashTicks = player.Dashing ? Math.Max(1, (int)player.DashFramesRemaining) : 0,
                    Previous = Math.Sign(state.Previous.X) + 1 + (Math.Sign(state.Previous.Y) + 1) * 3 + 9 * previous
                };
            }
            var physics = job.Parameters;
            var settings = new BeamGpuDevice.Settings {
                FrameDelta = 1f / job.Fps, RunSpeed = physics.RunSpeed * 10,
                Acceleration = physics.RunSpeed * 10 / Math.Max(1, physics.FramesToTopSpeed),
                Jump = physics.JumpForce, AirJump = physics.AirJumpForce,
                Gravity = physics.Gravity - physics.NativeGravity.Y * .02f, MaxFall = physics.MaxDownwardsSpeed * 8,
                DashSpeed = physics.DashSpeed * 10, DashTicks = Math.Max(1, (int)physics.DashFrames),
                Abilities = (int)job.Options.Abilities,
                OmniDash = !job.OmniDashUnlocked ? 0 : (job.Options.DisabledUpgrades & SearchUpgrades.OmniDash) == 0 ? 1 : 2,
                Seed = unchecked((uint)seed)
            };
            if (_device is VulkanBeamDevice { IsSearch: true } search)
                return Search(search, job, anchors, input, settings, out rollouts);
            if (job.Options.GpuSearch)
                for (int i = 0; i < input.Length; i++) input[i].Frames = Math.Min(96, input[i].Frames);
            _device.Screen(input, settings, _trials);
            rollouts = input.Length * BeamGpuDevice.TrialsPerAnchor;
            var proposals = new List<BeamGpuProposal>(input.Length * 2);
            for (int i = 0; i < input.Length; i++)
            {
                int first = BestTrial(i, input[i].Frames, job.Options.Abilities, -1);
                if (first < 0) continue;
                proposals.Add(new BeamGpuProposal(i, Decode(_trials[first])));
                int alternative = BestTrial(i, input[i].Frames, job.Options.Abilities, _trials[first].First);
                if (alternative >= 0) proposals.Add(new BeamGpuProposal(i, Decode(_trials[alternative])));
            }
            return proposals;
        }
        catch (Exception error) when (BeamGpuDevice.DriverFailure(error))
        {
            bool retryOpenCl = _device is VulkanBeamDevice;
            _device?.Dispose();
            _device = null;
            string detail = error.Message.Split('\r', '\n')[0];
            if (retryOpenCl)
            {
                _fallback = "GPU Assist fallback | ";
                _status = "Trying OpenCL. " + detail;
                _setup = Task.Run(() => BeamGpuDevice.Open("opencl"));
            }
            else _status = "CPU fallback. " + detail;
            return Array.Empty<BeamGpuProposal>();
        }
    }

    private unsafe IReadOnlyList<BeamGpuProposal> Search(VulkanBeamDevice device, SearchJob job,
        IReadOnlyList<BeamGpuAnchor> anchors, BeamGpuDevice.Anchor[] input, BeamGpuDevice.Settings settings, out int rollouts)
    {
        var route = new CheckpointRoute(job.Options);
        var goals = new VulkanBeamDevice.Goal[route.Count];
        for (int i = 0; i < goals.Length; i++)
            goals[i] = new VulkanBeamDevice.Goal { X = route[i].X, Y = route[i].Y,
                Radius = route[i].Gate?.HalfWidth ?? route[i].Radius, HalfHeight = route[i].Gate?.HalfHeight ?? 0 };
        for (int i = 0; i < input.Length; i++)
        {
            var state = anchors[i].State;
            var player = state.Player;
            if ((uint)state.Checkpoint >= goals.Length || !float.IsFinite(input[i].Scale))
                throw new InvalidOperationException("Invalid GPU Search start.");
            input[i].Flags |= (player.NormalJump ? 32 : 0) | (player.JumpCutBuffered ? 64 : 0) |
                (player.RecentlyJumped ? 128 : 0) | (state.Checkpoint << 8);
        }
        var p = job.Parameters;
        var options = new VulkanBeamDevice.SearchParams {
            HalfWidth = job.HalfWidth, HalfHeight = job.HalfHeight, OffsetX = Math.Abs(job.OffsetX), OffsetY = job.OffsetY,
            ApexGravity = p.ApexAntiGravity, ApexSpeed = p.ApexSpeedBonus, FastFall = p.FastFallMultiplier, Drag = p.TerminalDrag,
            Wallclips = job.Options.TryWallclips ? 1 : 0, WallJump = job.WallJumpUnlocked ? 1 : 0,
            MaxJumps = p.DoubleJumpUnlocked ? job.MaxAirJumps : 0, MaxDashes = p.DashUnlocked ? job.MaxDashes : 0
        };
        device.Search(input, settings, options, goals, _plans);
        rollouts = device.Trials;
        var proposals = new List<BeamGpuProposal>(VulkanBeamDevice.Finalists);
        for (int bucket = 0; bucket < _plans.Length; bucket++)
        {
            int index = bucket % input.Length;
            var plan = _plans[bucket];
            if (plan.Frames == 0) continue; // every lane rejected
            if (!float.IsFinite(plan.Score) || plan.Frames < 0 || plan.Frames > input[index].Frames ||
                plan.Progress < anchors[index].State.Checkpoint || plan.Progress > goals.Length ||
                plan.Clips < 0 || (plan.Clips > 0 && !job.Options.TryWallclips))
                throw new InvalidOperationException("Invalid Vulkan finalist.");
            var frames = new FrameInput[plan.Frames];
            int cursor = 0;
            int allowed = (settings.Abilities & 1) | ((settings.Abilities & 4) >> 1);
            for (int k = 0; cursor < frames.Length && k < VulkanBeamDevice.Segments; k++)
            {
                int code = (int)(plan.Rows[k] & 63), length = (int)(plan.Rows[k] >> 6);
                if (code >= 36 || ((code / 9) & ~allowed) != 0)
                    throw new InvalidOperationException("GPU Search returned a disallowed input.");
                length = Math.Min(length, frames.Length - cursor);
                Array.Fill(frames, DecodeInput(code), cursor, length);
                cursor += length;
            }
            if (cursor != frames.Length) throw new InvalidOperationException("Incomplete GPU Search input sequence.");
            bool duplicate = false;
            foreach (var other in proposals)
                if (other.Anchor == index && SectionSearch.SameRows(frames, other.Inputs)) { duplicate = true; break; }
            if (!duplicate) proposals.Add(new BeamGpuProposal(index, frames, plan.Clips > 0));
        }
        return proposals;
    }

    private int BestTrial(int anchor, int frameLimit, SearchAbilities allowed, int excludedFirst)
    {
        int baseIndex = anchor * BeamGpuDevice.TrialsPerAnchor, best = -1;
        int allowedButtons = ((allowed & SearchAbilities.Jump) != 0 ? 1 : 0) | ((allowed & SearchAbilities.Dash) != 0 ? 2 : 0);
        bool Legal(int input) => input >= 0 && input < 36 && ((input / 9) & ~allowedButtons) == 0;
        for (int i = baseIndex; i < baseIndex + BeamGpuDevice.TrialsPerAnchor; i++)
        {
            var trial = _trials[i];
            if (trial.First == excludedFirst || !float.IsFinite(trial.Score) || best >= 0 && trial.Score >= _trials[best].Score ||
                trial.FirstLength <= 0 || trial.SecondLength < 0 || trial.ThirdLength < 0 ||
                (long)trial.FirstLength + trial.SecondLength + trial.ThirdLength > frameLimit ||
                !Legal(trial.First) || !Legal(trial.Second) || !Legal(trial.Third)) continue;
            best = i;
        }
        return best;
    }

    private static FrameInput DecodeInput(int code)
    {
        int buttons = code / 9;
        return new FrameInput { X = code % 3 - 1, Y = code / 3 % 3 - 1,
            Held = ((buttons & 1) != 0 ? Buttons.Jump : 0) | ((buttons & 2) != 0 ? Buttons.Dash : 0) };
    }

    private static FrameInput[] Decode(BeamGpuDevice.Trial trial)
    {
        var frames = new FrameInput[trial.FirstLength + trial.SecondLength + trial.ThirdLength];
        void Write(int start, int count, int code)
        {
            Array.Fill(frames, DecodeInput(code), start, count);
        }
        Write(0, trial.FirstLength, trial.First);
        Write(trial.FirstLength, trial.SecondLength, trial.Second);
        Write(trial.FirstLength + trial.SecondLength, trial.ThirdLength, trial.Third);
        return frames;
    }

    public void Dispose()
    {
        _device?.Dispose();
        _device = null;
        if (_setup != null)
        {
            // A driver may still be compiling when the CPU finds a route or
            // the job is cancelled. Let the worker exit without waiting for it.
            _ = _setup.ContinueWith(finished =>
            {
                if (finished.IsCompletedSuccessfully) finished.Result.Dispose();
                else _ = finished.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _setup = null;
        }
    }
}
