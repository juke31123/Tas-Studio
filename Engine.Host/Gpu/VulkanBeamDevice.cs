#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using static VulkanNative;
using Kind = VulkanNative.Type;

// One worker owns one queue, a mapped buffer and a fence. Search also
// keeps its terrain and plan storage in device-local memory.
internal sealed unsafe partial class VulkanBeamDevice : BeamGpuDevice
{
    private const int LocalSize = 64;
    private static readonly int OutputOffset = sizeof(Settings) + MaxAnchors * sizeof(Anchor);
    private static readonly ulong BufferSize = (ulong)(OutputOffset + MaxAnchors * TrialsPerAnchor * sizeof(Trial));
    private readonly nint[] _commands = new nint[MaxAnchors];
    private nint _instance, _device, _queue, _buffer, _memory, _mapped, _layout, _pool, _set;
    private nint _pipelineLayout, _pipeline, _commandPool, _fence;
    private bool _inFlight;

    internal static VulkanBeamDevice Open(int[]? terrain = null, int trials = 16384)
    {
        if (!OperatingSystem.IsWindows() || IntPtr.Size != 8)
            throw new InvalidOperationException("Vulkan GPU Assist requires a 64-bit Windows worker.");
        if (sizeof(Settings) != 48 || sizeof(Anchor) != 60 || sizeof(Trial) != 28 ||
            MaxAnchors != 4 || TrialsPerAnchor != 512)
            throw new InvalidOperationException("Beam data layout no longer matches the Vulkan shader.");
        var gpu = new VulkanBeamDevice();
        if (terrain != null) gpu.ConfigureSearch(terrain, trials);
        try
        {
            var info = new InstanceInfo { Kind = Kind.Instance };
            Check(vkCreateInstance(&info, 0, out var instance), "create instance");
            gpu._instance = instance;
            Exception? lastError = null;
            foreach (var adapter in gpu.Adapters())
            {
                try
                {
                    gpu.Name = "Vulkan | " + adapter.Name;
                    gpu.Initialize(adapter.Device, adapter.Family);
                    if (terrain == null) gpu.CheckDispatch();
                    else gpu.UploadTerrain(terrain);
                    return gpu;
                }
                catch (InvalidOperationException error)
                {
                    gpu.ReleaseDevice();
                    lastError = error;
                }
            }
            throw lastError ?? new InvalidOperationException("No Vulkan GPU with a compute queue was found.");
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private readonly record struct Adapter(nint Device, uint Family, string Name, int Rank);

    private List<Adapter> Adapters()
    {
        uint count = 0;
        Check(vkEnumeratePhysicalDevices(_instance, ref count, null), "count devices");
        var adapters = new List<Adapter>();
        if (count == 0) return adapters;
        var devices = new nint[count];
        fixed (nint* list = devices)
            Check(vkEnumeratePhysicalDevices(_instance, ref count, list), "list devices");
        foreach (nint device in devices.AsSpan(0, (int)count))
        {
            vkGetPhysicalDeviceProperties(device, out var properties);
            // Prefer a discrete GPU. Software Vulkan implementations are CPU devices.
            int rank = properties.DeviceType switch { 2 => 0, 1 => 1, 3 => 2, _ => -1 };
            if (rank < 0) continue;
            uint families = 0;
            vkGetPhysicalDeviceQueueFamilyProperties(device, ref families, null);
            if (families == 0) continue;
            var queues = new QueueFamily[families];
            fixed (QueueFamily* list = queues)
                vkGetPhysicalDeviceQueueFamilyProperties(device, ref families, list);
            for (uint i = 0; i < families; i++)
            {
                if (queues[i].Count == 0 || (queues[i].Flags & QueueCompute) == 0) continue;
                adapters.Add(new Adapter(device, i, Marshal.PtrToStringUTF8((nint)properties.Name) ?? "GPU", rank));
                break;
            }
        }
        adapters.Sort((a, b) => a.Rank.CompareTo(b.Rank));
        return adapters;
    }

    private void Initialize(nint gpu, uint family)
    {
        float priority = 1;
        var queue = new QueueInfo { Kind = Kind.DeviceQueue, Family = family, Count = 1, Priorities = &priority };
        var deviceInfo = new DeviceInfo { Kind = Kind.Device, QueueCount = 1, Queues = &queue };
        Check(vkCreateDevice(gpu, &deviceInfo, 0, out var device), "create device");
        _device = device;
        vkGetDeviceQueue(_device, family, 0, out _queue);
        AllocateBuffer(gpu);
        BindBuffer();
        CreatePipeline();
        RecordCommands(family);
        var fence = new FenceInfo { Kind = Kind.Fence };
        Check(vkCreateFence(_device, &fence, 0, out var handle), "create fence");
        _fence = handle;
    }

    private void AllocateBuffer(nint gpu)
    {
        var info = new BufferInfo { Kind = Kind.Buffer, Size = _capacity,
            Usage = IsSearch ? CopySource | CopyDestination : BufferStorage };
        Check(vkCreateBuffer(_device, &info, 0, out var buffer), "create storage buffer");
        _buffer = buffer;
        vkGetBufferMemoryRequirements(_device, buffer, out var requirements);
        vkGetPhysicalDeviceMemoryProperties(gpu, out var memory);
        // Prefer cached readback. Host-coherent memory avoids flush/invalidate calls.
        uint index = uint.MaxValue;
        for (uint i = 0; i < memory.Count; i++)
        {
            if ((requirements.MemoryTypeBits & (1u << (int)i)) == 0) continue;
            uint flags = memory.Types[2 * i];
            if ((flags & (Visible | Coherent)) != (Visible | Coherent)) continue;
            index = i;
            if ((flags & Cached) != 0) break;
        }
        if (index == uint.MaxValue) throw new InvalidOperationException("No coherent Vulkan storage buffer memory.");
        var alloc = new AllocationInfo { Kind = Kind.MemoryAllocate, Size = requirements.Size, Index = index };
        Check(vkAllocateMemory(_device, &alloc, 0, out var allocation), "allocate buffer memory");
        _memory = allocation;
        Check(vkBindBufferMemory(_device, buffer, allocation, 0), "bind buffer memory");
        Check(vkMapMemory(_device, allocation, 0, _capacity, 0, out var mapped), "map buffer");
        _mapped = mapped;
        if (IsSearch) AllocateSearchMemory(memory);
    }

    private void BindBuffer()
    {
        var binding = new Binding { DescriptorType = DescriptorStorageBuffer, Count = 1, Stages = ShaderCompute };
        var descriptor = new DescriptorLayoutInfo { Kind = Kind.DescriptorLayout, Count = 1, Bindings = &binding };
        Check(vkCreateDescriptorSetLayout(_device, &descriptor, 0, out var layout), "create descriptor layout");
        _layout = layout;
        var size = new PoolSize { DescriptorType = DescriptorStorageBuffer, Count = 1 };
        var poolInfo = new DescriptorPoolInfo { Kind = Kind.DescriptorPool, MaxSets = 1, Count = 1, Sizes = &size };
        Check(vkCreateDescriptorPool(_device, &poolInfo, 0, out var pool), "create descriptor pool");
        _pool = pool;
        var setInfo = new SetInfo { Kind = Kind.AllocateSet, Pool = pool, Count = 1, Layouts = &layout };
        Check(vkAllocateDescriptorSets(_device, &setInfo, out _set), "allocate descriptor set");
        var view = new BufferView { Buffer = IsSearch ? _resident : _buffer, Range = _capacity };
        var write = new WriteInfo { Kind = Kind.WriteSet, Set = _set, Count = 1,
            DescriptorType = DescriptorStorageBuffer, Buffers = &view };
        vkUpdateDescriptorSets(_device, 1, &write, 0, 0);
        var pipelineInfo = new PipelineLayoutInfo { Kind = Kind.PipelineLayout, Count = 1, Layouts = &layout };
        var push = new PushRange { Stages = ShaderCompute, Size = sizeof(int) };
        if (IsSearch) { pipelineInfo.ConstantCount = 1; pipelineInfo.Constants = (nint)(&push); }
        Check(vkCreatePipelineLayout(_device, &pipelineInfo, 0, out var pipelineLayout), "create pipeline layout");
        _pipelineLayout = pipelineLayout;
    }

    private void CreatePipeline()
    {
        using var source = typeof(VulkanBeamDevice).Assembly.GetManifestResourceStream(IsSearch ? "TasStudio.BeamSearch.spv" : "TasStudio.BeamScreen.spv")
            ?? throw new InvalidOperationException("The Beam Vulkan shader is missing.");
        var code = new byte[source.Length];
        source.ReadExactly(code);
        nint module;
        fixed (byte* bytes = code)
        {
            var shader = new ShaderInfo { Kind = Kind.ShaderModule, Size = (nuint)code.Length, Code = bytes };
            Check(vkCreateShaderModule(_device, &shader, 0, out module), "load Beam shader");
        }
        try
        {
            fixed (byte* entry = "main"u8)
            {
                var stage = new ShaderStageInfo { Kind = Kind.ShaderStage, Stage = ShaderCompute, Module = module, Name = entry };
                var info = new PipelineInfo { Kind = Kind.ComputePipeline, Stage = stage, Layout = _pipelineLayout, BaseIndex = -1 };
                Check(vkCreateComputePipelines(_device, 0, 1, &info, 0, out var pipeline), "create Beam pipeline");
                _pipeline = pipeline;
            }
        }
        finally { vkDestroyShaderModule(_device, module, 0); }
    }

    // Reuse commands for the entire job. Assist varies the dispatch size.
    // Search uses one upload command and one multi-generation command.
    private void RecordCommands(uint family)
    {
        var poolInfo = new CommandPoolInfo { Kind = Kind.CommandPool, Family = family };
        Check(vkCreateCommandPool(_device, &poolInfo, 0, out var pool), "create command pool");
        _commandPool = pool;
        uint count = IsSearch ? 2u : MaxAnchors;
        var allocation = new CommandInfo { Kind = Kind.AllocateCommand, Pool = pool, Count = count };
        fixed (nint* list = _commands)
            Check(vkAllocateCommandBuffers(_device, &allocation, list), "allocate command buffers");
        var begin = new BeginInfo { Kind = Kind.BeginCommand };
        var barrier = new VulkanNative.Barrier { Kind = Kind.MemoryBarrier, Source = ShaderWrite, Destination = HostRead };
        nint set = _set;
        for (int i = 0; i < count; i++)
        {
            var command = _commands[i];
            Check(vkBeginCommandBuffer(command, &begin), "begin commands");
            vkCmdBindPipeline(command, BindCompute, _pipeline);
            vkCmdBindDescriptorSets(command, BindCompute, _pipelineLayout, 0, 1, &set, 0, 0);
            if (IsSearch) RecordSearch(command, i == 0);
            else
            {
                vkCmdDispatch(command, (uint)((i + 1) * TrialsPerAnchor / LocalSize), 1, 1);
                vkCmdPipelineBarrier(command, StageCompute, StageHost, 0, 1, &barrier, 0, 0, 0, 0);
            }
            Check(vkEndCommandBuffer(command), "finish commands");
        }
    }

    internal override void Screen(Anchor[] anchors, Settings settings, Trial[] results)
    {
        int count = anchors.Length * TrialsPerAnchor;
        if (IsSearch || _mapped == 0 || anchors.Length is < 1 or > MaxAnchors || results.Length < count)
            throw new InvalidOperationException("Invalid Vulkan Beam batch.");
        byte* data = (byte*)_mapped;
        *(Settings*)data = settings;
        anchors.AsSpan().CopyTo(new Span<Anchor>(data + sizeof(Settings), MaxAnchors));
        Submit(_commands[anchors.Length - 1]);
        new ReadOnlySpan<Trial>(data + OutputOffset, count).CopyTo(results);
    }

    private void Submit(nint command)
    {
        nint fence = _fence;
        var submit = new SubmitInfo { Kind = Kind.Submit, Count = 1, Commands = &command };
        Check(vkQueueSubmit(_queue, 1, &submit, fence), "submit Beam batch");
        _inFlight = true;
        Check(vkWaitForFences(_device, 1, &fence, 1, 5_000_000_000), "wait for Beam batch");
        _inFlight = false;
        Check(vkResetFences(_device, 1, &fence), "reset fence");
    }

    private static void Check(int result, string operation)
    {
        if (result != 0) throw new InvalidOperationException($"Could not {operation} (Vulkan {result}).");
    }

    private void ReleaseDevice()
    {
        if (_device == 0) return;
        if (_inFlight) vkDeviceWaitIdle(_device);
        _inFlight = false;
        if (_fence != 0) vkDestroyFence(_device, _fence, 0);
        if (_commandPool != 0) vkDestroyCommandPool(_device, _commandPool, 0);
        if (_pipeline != 0) vkDestroyPipeline(_device, _pipeline, 0);
        if (_pipelineLayout != 0) vkDestroyPipelineLayout(_device, _pipelineLayout, 0);
        if (_pool != 0) vkDestroyDescriptorPool(_device, _pool, 0);
        if (_layout != 0) vkDestroyDescriptorSetLayout(_device, _layout, 0);
        if (_mapped != 0) vkUnmapMemory(_device, _memory);
        if (_buffer != 0) vkDestroyBuffer(_device, _buffer, 0);
        if (_memory != 0) vkFreeMemory(_device, _memory, 0);
        if (_resident != 0) vkDestroyBuffer(_device, _resident, 0);
        if (_residentMemory != 0) vkFreeMemory(_device, _residentMemory, 0);
        _resident = _residentMemory = 0;
        vkDestroyDevice(_device, 0);
        _device = _queue = _buffer = _memory = _mapped = _layout = _pool = _set = 0;
        _pipelineLayout = _pipeline = _commandPool = _fence = 0;
    }

    public override void Dispose()
    {
        ReleaseDevice();
        if (_instance != 0) vkDestroyInstance(_instance, 0);
        _instance = 0;
    }
}
