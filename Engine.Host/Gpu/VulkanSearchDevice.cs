#nullable enable
using System;
using static VulkanNative;
using Kind = VulkanNative.Type;

// The staging allocation is host-visible. Only the new starts and finalists
// cross the bus per search batch. Terrain and both generations stay local.
internal sealed unsafe partial class VulkanBeamDevice
{
    internal const int Finalists = 16, Generations = 3, Segments = 12, MaxFrames = 320;
#pragma warning disable CS0649 // Shared shader layout, including GPU-written fields and padding.
    internal struct SearchParams
    {
        internal float HalfWidth, HalfHeight, OffsetX, OffsetY;
        internal float ApexGravity, ApexSpeed, FastFall, Drag;
        internal int Anchors, Groups, Goals, Wallclips;
        internal int MaxJumps, MaxDashes, WallJump, Reserved;
    }
    internal struct Goal { internal float X, Y, Radius, HalfHeight; } // Radius holds half-width for triggers.
    internal struct Plan
    {
        internal float Score;
        internal int Frames, Clips, Progress;
        // Bits 0-5 are the same input code as Assist. Upper bits hold duration.
        internal fixed uint Rows[Segments];
    }

#pragma warning restore CS0649
    private const int MaxGoals = 64, MaxGroups = 1024;
    private static readonly int GoalOffset = sizeof(Settings) + MaxAnchors * sizeof(Anchor) + sizeof(SearchParams);
    private static readonly int PlanOffset = GoalOffset + MaxGoals * sizeof(Goal);
    private static readonly int TerrainOffset = PlanOffset + (Finalists + MaxGroups * 2) * sizeof(Plan);
    private ulong _capacity = BufferSize;
    private nint _resident, _residentMemory;
    private int _groups;
    internal bool IsSearch => _groups != 0;
    internal int Trials => _groups * LocalSize * Generations;

    private void ConfigureSearch(int[] terrain, int trials)
    {
        if (trials is not (16384 or 32768 or 65536) || terrain.Length is < 4 or > 8388608 ||
            sizeof(Plan) != 64 || sizeof(SearchParams) != 64 || sizeof(Goal) != 16)
            throw new InvalidOperationException("Unsupported GPU Search batch or terrain layout.");
        _groups = trials / LocalSize;
        _capacity = (ulong)(TerrainOffset + terrain.Length * sizeof(int));
    }

    private void AllocateSearchMemory(MemoryProperties memory)
    {
        var info = new BufferInfo { Kind = Kind.Buffer, Size = _capacity, Usage = BufferStorage | CopySource | CopyDestination };
        Check(vkCreateBuffer(_device, &info, 0, out var buffer), "create search storage");
        _resident = buffer;
        vkGetBufferMemoryRequirements(_device, buffer, out var requirements);
        for (uint i = 0; i < memory.Count; i++)
        {
            if ((requirements.MemoryTypeBits & (1u << (int)i)) == 0 || (memory.Types[2 * i] & DeviceLocal) == 0) continue;
            var alloc = new AllocationInfo { Kind = Kind.MemoryAllocate, Size = requirements.Size, Index = i };
            Check(vkAllocateMemory(_device, &alloc, 0, out var allocation), "allocate search storage");
            _residentMemory = allocation;
            Check(vkBindBufferMemory(_device, buffer, allocation, 0), "bind search storage");
            return;
        }
        throw new InvalidOperationException("GPU Search requires device-local storage.");
    }

    private static void BarrierBetween(nint command, uint from, uint to, uint source, uint destination)
    {
        var barrier = new VulkanNative.Barrier { Kind = Kind.MemoryBarrier, Source = source, Destination = destination };
        vkCmdPipelineBarrier(command, from, to, 0, 1, &barrier, 0, 0, 0, 0);
    }

    private void RecordSearch(nint command, bool upload)
    {
        ulong start = upload ? (ulong)TerrainOffset : 0;
        var copy = new CopyRegion { Source = start, Destination = start, Size = upload ? _capacity - start : (ulong)PlanOffset };
        vkCmdCopyBuffer(command, _buffer, _resident, 1, &copy);
        BarrierBetween(command, StageTransfer, StageCompute, TransferWrite, ShaderRead);
        if (upload) return;
        for (int generation = 0; generation <= Generations; generation++)
        {
            int value = generation;
            vkCmdPushConstants(command, _pipelineLayout, ShaderCompute, 0, sizeof(int), &value);
            vkCmdDispatch(command, generation == Generations ? Finalists : (uint)_groups, 1, 1);
            if (generation != Generations)
                BarrierBetween(command, StageCompute, StageCompute, ShaderWrite, ShaderRead | ShaderWrite);
        }
        BarrierBetween(command, StageCompute, StageTransfer, ShaderWrite, TransferRead);
        copy = new CopyRegion { Source = (ulong)PlanOffset, Destination = (ulong)PlanOffset, Size = (ulong)(Finalists * sizeof(Plan)) };
        vkCmdCopyBuffer(command, _resident, _buffer, 1, &copy);
        BarrierBetween(command, StageTransfer, StageHost, TransferWrite, HostRead);
    }

    private void UploadTerrain(int[] terrain)
    {
        terrain.AsSpan().CopyTo(new Span<int>((byte*)_mapped + TerrainOffset, terrain.Length));
        Submit(_commands[0]);
    }

    internal void Search(Anchor[] anchors, Settings settings, SearchParams options, Goal[] goals, Plan[] results)
    {
        if (!IsSearch || _mapped == 0 || anchors.Length is < 1 or > MaxAnchors || results.Length < Finalists ||
            goals.Length is < 1 or > MaxGoals || Array.Exists(anchors, a => a.Frames is < 1 or > MaxFrames))
            throw new InvalidOperationException("Invalid GPU Search batch.");
        byte* data = (byte*)_mapped;
        *(Settings*)data = settings;
        anchors.AsSpan().CopyTo(new Span<Anchor>(data + sizeof(Settings), MaxAnchors));
        options.Anchors = anchors.Length;
        options.Groups = _groups;
        options.Goals = goals.Length;
        *(SearchParams*)(data + OutputOffset) = options;
        goals.AsSpan().CopyTo(new Span<Goal>(data + GoalOffset, MaxGoals));
        Submit(_commands[1]);
        new ReadOnlySpan<Plan>(data + PlanOffset, Finalists).CopyTo(results);
    }

    // Exercise the real pipeline even in the portable first-use helper.
    internal static string ProbeSearch()
    {
        using var gpu = Open(new int[4]);
        var plans = new Plan[Finalists];
        gpu.Search(new[] { new Anchor { Scale = 1, Frames = 3, Previous = 4 } },
            new Settings { FrameDelta = 1f / 60, Seed = 17, MaxFall = 800 },
            new SearchParams { HalfWidth = 20, HalfHeight = 27 },
            new[] { new Goal { X = 100, Radius = 10 } }, plans);
        foreach (var plan in plans)
            if (!float.IsFinite(plan.Score) || Math.Abs(plan.Score - 90f) > .01f ||
                plan.Frames != 1 || plan.Progress != 0 || plan.Clips != 0)
                throw new InvalidOperationException($"Unexpected GPU Search test result (score {plan.Score}, frames {plan.Frames}, checkpoints {plan.Progress}, clips {plan.Clips}).");
        return gpu.Name;
    }
}
