using System;
using System.Linq;
using Igtap.Tas.Core;
using Igtap.Tas.Core.Search;
using static VulkanBeamDevice;
using Anchor = BeamGpuDevice.Anchor;
using Settings = BeamGpuDevice.Settings;

// Optional hardware suite. Tests the actual packed map, shader, readback and
// replayable input encoding without requiring a personal recording.
internal static unsafe class GpuSearchProbe
{
    private static int _checks;
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        _checks++;
    }

    private static readonly SearchParams Player = new SearchParams {
        HalfWidth = 20.5f, HalfHeight = 27, OffsetX = 5, ApexGravity = 6, ApexSpeed = 6,
        FastFall = 1.3f, Drag = .2f, Wallclips = 1
    };
    private static readonly Settings Movement = new Settings {
        FrameDelta = 1f/144, RunSpeed = 460, Acceleration = 460/4.5f, Gravity = 27, MaxFall = 800,
        Jump = 805, AirJump = 745, DashSpeed = 1670, DashTicks = 10, Seed = 20264, Abilities = 1
    };
    private static SearchBody Box(float x0, float y0, float x1, float y1, string kind = "solid") =>
        new SearchBody { MinX = x0, MinY = y0, MaxX = x1, MaxY = y1, Kind = kind };

    private static Plan[] Run(VulkanBeamDevice gpu, Anchor[] inputs, Settings s, SearchParams shape, params Goal[] goals)
    {
        var result = new Plan[Finalists];
        gpu.Search(inputs, s, shape, goals, result);
        for (int i = 0; i < result.Length; i++)
        {
            var p = result[i];
            if (p.Frames == 0) continue;
            Check(p.Frames > 0 && p.Frames <= inputs[i % inputs.Length].Frames && float.IsFinite(p.Score), "Invalid length or score");
            Check(p.Progress >= 0 && p.Progress <= goals.Length, "Out-of-order checkpoint progress");
            int remaining = p.Frames, allowed = (s.Abilities & 1) | ((s.Abilities & 4) >> 1);
            for (int k = 0; k < Segments && remaining > 0; k++)
            {
                int code = (int)(p.Rows[k] & 63);
                Check(code < 36 && ((code / 9) & ~allowed) == 0, "Restricted input was returned");
                remaining -= (int)(p.Rows[k] >> 6);
            }
            Check(remaining <= 0, "Truncated plan");
        }
        return result;
    }

    private static void Main()
    {
        var start = new Anchor { Y = 27, Scale = 1, Flags = 5, Frames = 100, Previous = 4 };
        var settings = Movement;
        settings.Abilities = 0;
        var shape = Player;
        shape.Wallclips = 0;
        var goals = new[] { new Goal { X = 45, Y = 27, Radius = 10 }, new Goal { X = 100, Y = 27, Radius = 10 } };
        var floor = Box(-600, -60, 600, 0);
        var job = new SearchJob { HalfWidth = 20.5f, HalfHeight = 27, OffsetX = 5, Geometry = new[] { floor } };
        foreach (int size in new[] { 16384, 32768, 65536 })
        {
            using var gpu = Open(BeamTerrain.Build(job), size);
            Check(gpu.Trials == 3 * size, "Wrong generation count");
            int count = 0;
            foreach (int fps in new[] { 30, 50, 60, 100, 120, 144, 165, 244, 280 })
            {
                settings.FrameDelta = 1f/fps;
                start.Frames = fps;
                count = 1 + count % 4;
                var inputs = Enumerable.Repeat(start, count).ToArray();
                var a = Run(gpu, inputs, settings, shape, goals);
                Check(a.Any(p => p.Progress == 2), "Open track did not finish at " + fps);
                var b = Run(gpu, inputs, settings, shape, goals);
                Check(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(
                    System.Runtime.InteropServices.MemoryMarshal.AsBytes(b.AsSpan())), "Nondeterministic output");
            }
        }
        settings.FrameDelta = 1f/144;
        start.Frames = 90;
        using (var gpu = Open(BeamTerrain.Build(job)))
        {
            var charges = shape;
            charges.MaxJumps = 1; charges.MaxDashes = 2; charges.WallJump = 1;
            var dash = start;
            dash.AirJumps = 1; dash.Dashes = 2;
            foreach (int abilities in new[] { 0, 1, 3, 4, 5, 15 })
            foreach (int omni in new[] { 0, 1, 2 })
            {
                var test = settings;
                test.Abilities = abilities; test.OmniDash = omni;
                var plans = Run(gpu, new[] { dash }, test, charges, goals);
                Check(plans.Any(p => p.Frames > 0), "No legal path for ability mask " + abilities);
            }
        }
        foreach (string obstacle in new[] { "solid", "hazard", "forbidden", "polygon", "box", "unsupported" })
        {
            var barrier = Box(67,-100,67.1f,400, obstacle == "hazard" || obstacle == "unsupported" ? obstacle : "solid");
            barrier.PhysicsBox = obstacle == "box";
            if (obstacle == "polygon")
            {
                barrier.MaxX = 79;
                barrier.Vertices = new[] { new MotionVector(67,-100),new MotionVector(79,400),new MotionVector(67,400) };
            }
            job.Geometry = obstacle == "forbidden" ? new[] { floor } : new[] { floor, barrier };
            job.Options.ForbiddenZones = obstacle == "forbidden"
                ? new[] { new ForbiddenZone { MinX = 67, MaxX = 67.1f, MinY = -100, MaxY = 400 } } : Array.Empty<ForbiddenZone>();
            using var gpu = Open(BeamTerrain.Build(job));
            var plans = Run(gpu, new[] { start }, settings, shape, goals);
            Check(plans.Any(p => p.Progress == 2) == (obstacle == "box" || obstacle == "unsupported"), "Bad sweep for " + obstacle);
        }
        foreach (int side in new[] { -1, 1 })
        {
            var wall = side < 0 ? Box(-96,-87,0,320) : Box(0,-87,96,320);
            job.Geometry = new[] { wall };
            var back = new Anchor { X = -side*15.5144f, Y = -69.305f, Vy = 50, Previous = 4, Frames = 145,
                Phase = .01208333f, Scale = 1, Flags = 32 | 64 | (side<0 ? 4 : 0) };
            var goal = new Goal { X = -side*9, Y = 212, Radius = 24 };
            using var gpu = Open(BeamTerrain.Build(job));
            var plans = Run(gpu, new[] { back }, Movement, Player, goal);
            Check(plans.Any(p => p.Clips >= 2), "No double wallclip on side " + side);
            Check(Run(gpu, new[] { back }, Movement, shape, goal).All(p => p.Clips == 0), "Disabled wallclip proposed");
            wall.IgnoreGroundRay = true;
            using var noGround = Open(BeamTerrain.Build(job));
            Check(Run(noGround, new[] { back }, Movement, Player, goal).All(p => p.Clips == 0), "Non-ground layer used for jump");
            wall.IgnoreGroundRay = false;
            var blocker = Box(-8,-100,8,340);
            blocker.BlocksGroundRay = true;
            job.Geometry = new[] { wall, blocker };
            using var blocked = Open(BeamTerrain.Build(job));
            Check(Run(blocked, new[] { back }, Movement, Player, goal).All(p => p.Clips == 0), "Blocking layer ignored");
        }
        Console.WriteLine($"GPU Search passed {_checks} hardware checks.");
    }
}
