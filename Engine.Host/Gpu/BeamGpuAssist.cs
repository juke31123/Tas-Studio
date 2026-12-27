using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;

internal sealed class BeamGpuAssist : IBeamGpuScreen, IDisposable
{
    private Task<OpenClBeamDevice> _setup = Task.Run(OpenClBeamDevice.Open);
    private OpenClBeamDevice _device;
    private readonly OpenClBeamDevice.Trial[] _trials =
        new OpenClBeamDevice.Trial[OpenClBeamDevice.MaxAnchors * OpenClBeamDevice.TrialsPerAnchor];
    private string _status = "Preparing OpenCL GPU";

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
                _status = _device.Name;
            }
            if (_device == null || anchors.Count == 0) return Array.Empty<BeamGpuProposal>();
            var input = new OpenClBeamDevice.Anchor[anchors.Count];
            for (int i = 0; i < input.Length; i++)
            {
                var state = anchors[i].State;
                var player = state.Player;
                int previous = ((int)state.Previous.Held & (int)Buttons.Jump) != 0 ? 1 : 0;
                if (state.Previous.Down(Buttons.Dash)) previous |= 2;
                input[i] = new OpenClBeamDevice.Anchor {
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
            var settings = new OpenClBeamDevice.Settings {
                FrameDelta = 1f / job.Fps, RunSpeed = physics.RunSpeed * 10,
                Acceleration = physics.RunSpeed * 10 / Math.Max(1, physics.FramesToTopSpeed),
                Jump = physics.JumpForce, AirJump = physics.AirJumpForce,
                Gravity = physics.Gravity - physics.NativeGravity.Y * .02f, MaxFall = physics.MaxDownwardsSpeed * 8,
                DashSpeed = physics.DashSpeed * 10, DashTicks = Math.Max(1, (int)physics.DashFrames),
                Abilities = (int)job.Options.Abilities,
                OmniDash = !job.OmniDashUnlocked ? 0 : (job.Options.DisabledUpgrades & SearchUpgrades.OmniDash) == 0 ? 1 : 2,
                Seed = unchecked((uint)seed)
            };
            _device.Screen(input, settings, _trials);
            rollouts = input.Length * OpenClBeamDevice.TrialsPerAnchor;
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
        catch (Exception error) when (error is InvalidOperationException || error is DllNotFoundException ||
            error is EntryPointNotFoundException || error is BadImageFormatException)
        {
            _device?.Dispose();
            _device = null;
            string detail = error.Message.Split('\r', '\n')[0];
            _status = "CPU fallback. " + detail;
            return Array.Empty<BeamGpuProposal>();
        }
    }

    private int BestTrial(int anchor, int frameLimit, SearchAbilities allowed, int excludedFirst)
    {
        int baseIndex = anchor * OpenClBeamDevice.TrialsPerAnchor, best = -1;
        int allowedButtons = ((allowed & SearchAbilities.Jump) != 0 ? 1 : 0) | ((allowed & SearchAbilities.Dash) != 0 ? 2 : 0);
        bool Legal(int input) => input >= 0 && input < 36 && ((input / 9) & ~allowedButtons) == 0;
        for (int i = baseIndex; i < baseIndex + OpenClBeamDevice.TrialsPerAnchor; i++)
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

    private static FrameInput[] Decode(OpenClBeamDevice.Trial trial)
    {
        var frames = new FrameInput[trial.FirstLength + trial.SecondLength + trial.ThirdLength];
        void Write(int start, int count, int code)
        {
            int buttons = code / 9;
            Array.Fill(frames, new FrameInput { X = code % 3 - 1, Y = code / 3 % 3 - 1,
                Held = ((buttons & 1) != 0 ? Buttons.Jump : 0) | ((buttons & 2) != 0 ? Buttons.Dash : 0) }, start, count);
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
