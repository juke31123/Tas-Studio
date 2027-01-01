using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static BeamGpuDevice;

// Optional hardware test. Run on a PC with both drivers, outside Unity.
internal static class BeamGpuProbe
{
    private static void Main(string[] args)
    {
        Environment.SetEnvironmentVariable("TAS_STUDIO_GPU", null);
        if (args.Length != 0)
        {
            // Simulate missing drivers in this process only, before any native calls.
            bool none = args[0] == "no-drivers";
            NativeLibrary.SetDllImportResolver(typeof(BeamGpuDevice).Assembly, (name, _, _) =>
            {
                if (name == "vulkan-1.dll" || (none && name == "OpenCL.dll"))
                    throw new DllNotFoundException(name);
                return 0;
            });
            try
            {
                using var fallback = Open();
                if (none || fallback is not OpenClBeamDevice) throw new Exception("Wrong fallback.");
                Console.WriteLine(fallback.Name);
            }
            catch (InvalidOperationException e) when (none && e.Message.Contains("Vulkan") && e.Message.Contains("OpenCL"))
            { Console.WriteLine("Both drivers unavailable as expected."); }
            return;
        }
        using var vk = Open();
        using var cl = Open("opencl");
        if (vk is not VulkanBeamDevice) throw new Exception("Vulkan did not pass automatic selection.");
        Console.WriteLine(vk.Name + " / " + cl.Name);
        Console.WriteLine("GPU Search preflight: " + VulkanBeamDevice.ProbeSearch());
        var a = new Trial[MaxAnchors * TrialsPerAnchor];
        var b = new Trial[a.Length];
        var repeat = new Trial[a.Length];
        var inputs = new[] {
            new Anchor { TargetX=256, TargetY=10, Radius=12, Scale=1, Frames=16, Flags=5, Previous=4, Dashes=2 },
            new Anchor { X=50, Y=60, TargetX=-256, TargetY=35, Scale=1, Phase=.011f, Frames=23, Flags=10, Previous=3, Vy=-30 },
            new Anchor { TargetX=30, TargetY=240, Scale=.5f, Phase=.019f, Frames=35, Flags=16, Previous=7, AirJumps=1, Dashes=1 },
            new Anchor { X=100, Vx=-120, Vy=180, DashTicks=2, TargetX=40, TargetY=256, Scale=1, Frames=1, Flags=4, Previous=14 }
        };
        var settings = new Settings { RunSpeed=460, Acceleration=60, Jump=805, AirJump=700,
            Gravity=27, MaxFall=800, DashSpeed=1670, DashTicks=10 };
        int checkedRows = 0, rejected = 0;
        float maxError = 0;
        foreach (int fps in new[] { 30, 50, 60, 100, 120, 144, 165, 244, 280 })
        foreach (int abilities in new[] { 0, 1, 4, 15 })
        foreach (int omni in new[] { 0, 1, 2 })
        foreach (int size in new[] { 4, 1, 3, 2 })
        {
            var batch = inputs[..size];
            settings.FrameDelta = 1f / fps;
            settings.Abilities = abilities;
            settings.OmniDash = omni;
            settings.Seed = unchecked((uint)(fps * 747796405 + size + omni));
            vk.Screen(batch, settings, a);
            cl.Screen(batch, settings, b);
            vk.Screen(batch, settings, repeat);
            for (int i = 0; i < size * TrialsPerAnchor; i++)
            {
                var x = a[i]; var y = b[i];
                checkedRows++;
                if (float.IsPositiveInfinity(x.Score) && float.IsPositiveInfinity(y.Score) &&
                    float.IsPositiveInfinity(repeat[i].Score)) { rejected++; continue; }
                float error = Math.Abs(x.Score - y.Score);
                if (!float.IsFinite(error) || error > .001f || !x.Equals(repeat[i]) ||
                    x.First != y.First || x.Second != y.Second || x.Third != y.Third ||
                    x.FirstLength != y.FirstLength || x.SecondLength != y.SecondLength || x.ThirdLength != y.ThirdLength)
                    throw new Exception($"Mismatch at {fps} FPS, abilities {abilities}, omni {omni}, size {size}, trial {i}, scores {x.Score}/{y.Score}.");
                maxError = Math.Max(maxError, error);
            }
        }
        if (rejected == 0) throw new Exception("No restricted dash tested.");
        Console.WriteLine($"{checkedRows} trials agreed, {rejected} restricted. Maximum score error {maxError}.");
        foreach (var device in new[] { vk, cl })
        {
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 500; i++) { settings.Seed++; device.Screen(inputs, settings, a); }
            Console.WriteLine($"{device.Name}: {watch.Elapsed.TotalMilliseconds:F1} ms for 500 batches.");
        }
    }
}
