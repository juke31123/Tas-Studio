#nullable enable
using System;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal abstract class BeamGpuDevice : IDisposable
{
    internal const int TrialsPerAnchor = 512;
    internal const int MaxAnchors = 4;
    internal string Name { get; private protected set; } = "";
    internal abstract void Screen(Anchor[] anchors, Settings settings, Trial[] results);
    public abstract void Dispose();

    internal static bool DriverFailure(Exception error) =>
        error is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    internal static BeamGpuDevice Open(string? backend = null)
    {
        backend ??= Environment.GetEnvironmentVariable("TAS_STUDIO_GPU");
        backend = string.IsNullOrWhiteSpace(backend) ? "auto" : backend.Trim().ToLowerInvariant();
        if (backend == "opencl") return OpenClBeamDevice.Open();
        if (backend == "vulkan") return VulkanBeamDevice.Open();
        if (backend != "auto") throw new InvalidOperationException("Choose auto, vulkan or opencl.");
        try { return VulkanBeamDevice.Open(); }
        catch (Exception vk) when (DriverFailure(vk))
        {
            try { return OpenClBeamDevice.Open(); }
            catch (Exception cl) when (DriverFailure(cl))
            {
                throw new InvalidOperationException("Vulkan: " + vk.Message.Split('\r', '\n')[0] +
                    " OpenCL: " + cl.Message.Split('\r', '\n')[0], cl);
            }
        }
    }

    // Shared scalar layout for OpenCL and the Vulkan std430 storage buffer.
    [StructLayout(LayoutKind.Sequential)]
    internal struct Anchor
    {
        internal float X, Y, Vx, Vy, TargetX, TargetY, Radius, Phase, Scale;
        internal int Frames, Flags, AirJumps, Dashes, DashTicks, Previous;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Settings
    {
        internal float FrameDelta, RunSpeed, Acceleration, Jump, AirJump, Gravity, MaxFall, DashSpeed;
        internal int DashTicks, Abilities, OmniDash;
        internal uint Seed;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Trial
    {
        internal float Score;
        internal int First, Second, Third, FirstLength, SecondLength, ThirdLength;
    }

    protected void CheckDispatch()
    {
        var anchors = new Anchor[MaxAnchors];
        for (int i = 0; i < anchors.Length; i++)
            anchors[i] = new Anchor { TargetX = 256 + i * 64, Scale = 1, Frames = 4, Flags = 5, Previous = 4 };
        var settings = new Settings
        {
            FrameDelta = 1f / 60, RunSpeed = 460, Acceleration = 60, Jump = 805, AirJump = 700,
            Gravity = 27, MaxFall = 800, DashSpeed = 1670, DashTicks = 10, Abilities = 1, Seed = 1
        };
        var trials = new Trial[TrialsPerAnchor * MaxAnchors];
        Screen(anchors, settings, trials);
        for (int i = 0; i < trials.Length; i++)
        {
            var trial = trials[i];
            // Four frames allow at most three PUs, with no dashes. A stale
            // output, skipped anchor or wrong buffer stride must fail the probe.
            float target = anchors[i / TrialsPerAnchor].TargetX;
            if (!float.IsFinite(trial.Score) || Math.Abs(trial.Score - 1.25f * target) > 24 ||
                trial.First is < 0 or >= 18 || trial.Second is < 0 or >= 18 || trial.Third is < 0 or >= 18 ||
                trial.FirstLength <= 0 || trial.SecondLength < 0 || trial.ThirdLength < 0 ||
                (long)trial.FirstLength + trial.SecondLength + trial.ThirdLength > 4)
                throw new InvalidOperationException("The GPU returned invalid Beam test results.");
        }
    }
}
