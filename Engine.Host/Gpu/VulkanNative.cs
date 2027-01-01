using System.Runtime.InteropServices;

// Small Vulkan 1.0 compute surface for the Windows x64 workers. All handles
// are 64 bits here. The loader comes from System32, like the OpenCL loader.
internal static unsafe class VulkanNative
{
    private const string Loader = "vulkan-1.dll";
    internal const uint QueueCompute = 2, BufferStorage = 0x20, DescriptorStorageBuffer = 7,
        ShaderCompute = 0x20, BindCompute = 1, Visible = 2, Coherent = 4, Cached = 8,
        StageCompute = 0x800, StageHost = 0x4000, ShaderWrite = 0x40, HostRead = 0x2000,
        CopySource = 1, CopyDestination = 2, DeviceLocal = 1, StageTransfer = 0x1000,
        TransferRead = 0x800, TransferWrite = 0x1000, ShaderRead = 0x20;

    internal enum Type : uint
    {
        Instance = 1, DeviceQueue = 2, Device = 3, Submit = 4, MemoryAllocate = 5, Fence = 8,
        Buffer = 12, ShaderModule = 16, ShaderStage = 18, ComputePipeline = 29, PipelineLayout = 30,
        DescriptorLayout = 32, DescriptorPool = 33, AllocateSet = 34, WriteSet = 35, CommandPool = 39,
        AllocateCommand = 40, BeginCommand = 42, MemoryBarrier = 46
    }

    // The properties queries write complete Vulkan 1.0 structs, including
    // limits and heaps. Reserve room for the unread tails of both structs.
    [StructLayout(LayoutKind.Sequential, Size = 1024)]
    internal struct Properties
    {
        internal uint ApiVersion, DriverVersion, Vendor, Device, DeviceType;
        internal fixed byte Name[256];
    }

    [StructLayout(LayoutKind.Sequential, Size = 520)]
    internal struct MemoryProperties
    {
        internal uint Count;
        internal fixed uint Types[64]; // pairs of property flags and heap index
    }

    internal struct QueueFamily { internal uint Flags, Count, TimestampBits, Width, Height, Depth; }
    internal struct Requirements { internal ulong Size, Alignment; internal uint MemoryTypeBits; }

    internal struct InstanceInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags; internal nint Application;
        internal uint LayerCount; internal nint Layers; internal uint ExtensionCount; internal nint Extensions;
    }
    internal struct QueueInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, Family, Count; internal float* Priorities;
    }
    internal struct DeviceInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, QueueCount; internal QueueInfo* Queues;
        internal uint LayerCount; internal nint Layers; internal uint ExtensionCount; internal nint Extensions, Features;
    }
    internal struct BufferInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags; internal ulong Size;
        internal uint Usage, SharingMode, FamilyCount; internal nint Families;
    }
    internal struct AllocationInfo
    {
        internal Type Kind; internal nint Next; internal ulong Size; internal uint Index;
    }
    internal struct Binding
    {
        internal uint Index, DescriptorType, Count, Stages; internal nint Samplers;
    }
    internal struct DescriptorLayoutInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, Count; internal Binding* Bindings;
    }
    internal struct PoolSize { internal uint DescriptorType, Count; }
    internal struct DescriptorPoolInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, MaxSets, Count; internal PoolSize* Sizes;
    }
    internal struct SetInfo
    {
        internal Type Kind; internal nint Next, Pool; internal uint Count; internal nint* Layouts;
    }
    internal struct BufferView { internal nint Buffer; internal ulong Offset, Range; }
    internal struct WriteInfo
    {
        internal Type Kind; internal nint Next, Set; internal uint Binding, ArrayElement, Count, DescriptorType;
        internal nint Images; internal BufferView* Buffers; internal nint Texels;
    }
    internal struct PipelineLayoutInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, Count; internal nint* Layouts;
        internal uint ConstantCount; internal nint Constants;
    }
    internal struct ShaderInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags; internal nuint Size; internal byte* Code;
    }
    internal struct ShaderStageInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags, Stage;
        internal nint Module; internal byte* Name; internal nint Specialization;
    }
    internal struct PipelineInfo
    {
        internal Type Kind; internal nint Next; internal uint Flags; internal ShaderStageInfo Stage;
        internal nint Layout, Base; internal int BaseIndex;
    }
    internal struct CommandPoolInfo { internal Type Kind; internal nint Next; internal uint Flags, Family; }
    internal struct CommandInfo { internal Type Kind; internal nint Next, Pool; internal uint Level, Count; }
    internal struct BeginInfo { internal Type Kind; internal nint Next; internal uint Flags; internal nint Inheritance; }
    internal struct Barrier { internal Type Kind; internal nint Next; internal uint Source, Destination; }
    internal struct FenceInfo { internal Type Kind; internal nint Next; internal uint Flags; }
    internal struct CopyRegion { internal ulong Source, Destination, Size; }
    internal struct PushRange { internal uint Stages, Offset, Size; }
    internal struct SubmitInfo
    {
        internal Type Kind; internal nint Next; internal uint WaitCount; internal nint Waits, WaitStages;
        internal uint Count; internal nint* Commands; internal uint SignalCount; internal nint Signals;
    }

    [DllImport(Loader)] internal static extern int vkCreateInstance(InstanceInfo* info, nint allocator, out nint instance);
    [DllImport(Loader)] internal static extern void vkDestroyInstance(nint instance, nint allocator);
    [DllImport(Loader)] internal static extern int vkEnumeratePhysicalDevices(nint instance, ref uint count, nint* devices);
    [DllImport(Loader)] internal static extern void vkGetPhysicalDeviceProperties(nint gpu, out Properties properties);
    [DllImport(Loader)] internal static extern void vkGetPhysicalDeviceMemoryProperties(nint gpu, out MemoryProperties memory);
    [DllImport(Loader)] internal static extern void vkGetPhysicalDeviceQueueFamilyProperties(nint gpu, ref uint count, QueueFamily* families);
    [DllImport(Loader)] internal static extern int vkCreateDevice(nint gpu, DeviceInfo* info, nint allocator, out nint device);
    [DllImport(Loader)] internal static extern void vkDestroyDevice(nint device, nint allocator);
    [DllImport(Loader)] internal static extern void vkGetDeviceQueue(nint device, uint family, uint index, out nint queue);
    [DllImport(Loader)] internal static extern int vkCreateBuffer(nint device, BufferInfo* info, nint allocator, out nint buffer);
    [DllImport(Loader)] internal static extern void vkDestroyBuffer(nint device, nint buffer, nint allocator);
    [DllImport(Loader)] internal static extern void vkGetBufferMemoryRequirements(nint device, nint buffer, out Requirements requirements);
    [DllImport(Loader)] internal static extern int vkAllocateMemory(nint device, AllocationInfo* info, nint allocator, out nint memory);
    [DllImport(Loader)] internal static extern void vkFreeMemory(nint device, nint memory, nint allocator);
    [DllImport(Loader)] internal static extern int vkBindBufferMemory(nint device, nint buffer, nint memory, ulong offset);
    [DllImport(Loader)] internal static extern int vkMapMemory(nint device, nint memory, ulong offset, ulong size, uint flags, out nint mapped);
    [DllImport(Loader)] internal static extern void vkUnmapMemory(nint device, nint memory);
    [DllImport(Loader)] internal static extern int vkCreateDescriptorSetLayout(nint device, DescriptorLayoutInfo* info, nint allocator, out nint layout);
    [DllImport(Loader)] internal static extern void vkDestroyDescriptorSetLayout(nint device, nint layout, nint allocator);
    [DllImport(Loader)] internal static extern int vkCreateDescriptorPool(nint device, DescriptorPoolInfo* info, nint allocator, out nint pool);
    [DllImport(Loader)] internal static extern void vkDestroyDescriptorPool(nint device, nint pool, nint allocator);
    [DllImport(Loader)] internal static extern int vkAllocateDescriptorSets(nint device, SetInfo* info, out nint set);
    [DllImport(Loader)] internal static extern void vkUpdateDescriptorSets(nint device, uint count, WriteInfo* writes, uint copies, nint source);
    [DllImport(Loader)] internal static extern int vkCreatePipelineLayout(nint device, PipelineLayoutInfo* info, nint allocator, out nint layout);
    [DllImport(Loader)] internal static extern void vkDestroyPipelineLayout(nint device, nint layout, nint allocator);
    [DllImport(Loader)] internal static extern int vkCreateShaderModule(nint device, ShaderInfo* info, nint allocator, out nint module);
    [DllImport(Loader)] internal static extern void vkDestroyShaderModule(nint device, nint module, nint allocator);
    [DllImport(Loader)] internal static extern int vkCreateComputePipelines(nint device, nint cache, uint count, PipelineInfo* info, nint allocator, out nint pipeline);
    [DllImport(Loader)] internal static extern void vkDestroyPipeline(nint device, nint pipeline, nint allocator);
    [DllImport(Loader)] internal static extern int vkCreateCommandPool(nint device, CommandPoolInfo* info, nint allocator, out nint pool);
    [DllImport(Loader)] internal static extern void vkDestroyCommandPool(nint device, nint pool, nint allocator);
    [DllImport(Loader)] internal static extern int vkAllocateCommandBuffers(nint device, CommandInfo* info, nint* commands);
    [DllImport(Loader)] internal static extern int vkBeginCommandBuffer(nint command, BeginInfo* info);
    [DllImport(Loader)] internal static extern void vkCmdBindPipeline(nint command, uint bindPoint, nint pipeline);
    [DllImport(Loader)] internal static extern void vkCmdBindDescriptorSets(nint command, uint bindPoint, nint layout, uint first, uint count, nint* sets, uint offsetCount, nint offsets);
    [DllImport(Loader)] internal static extern void vkCmdDispatch(nint command, uint x, uint y, uint z);
    [DllImport(Loader)] internal static extern void vkCmdCopyBuffer(nint command, nint source, nint destination, uint count, CopyRegion* regions);
    [DllImport(Loader)] internal static extern void vkCmdPushConstants(nint command, nint layout, uint stages, uint offset, uint size, void* values);
    [DllImport(Loader)] internal static extern void vkCmdPipelineBarrier(nint command, uint source, uint destination, uint dependencies, uint count, Barrier* barriers, uint buffers, nint bufferBarriers, uint images, nint imageBarriers);
    [DllImport(Loader)] internal static extern int vkEndCommandBuffer(nint command);
    [DllImport(Loader)] internal static extern int vkCreateFence(nint device, FenceInfo* info, nint allocator, out nint fence);
    [DllImport(Loader)] internal static extern void vkDestroyFence(nint device, nint fence, nint allocator);
    [DllImport(Loader)] internal static extern int vkQueueSubmit(nint queue, uint count, SubmitInfo* info, nint fence);
    [DllImport(Loader)] internal static extern int vkWaitForFences(nint device, uint count, nint* fences, uint waitAll, ulong timeout);
    [DllImport(Loader)] internal static extern int vkResetFences(nint device, uint count, nint* fences);
    [DllImport(Loader)] internal static extern int vkDeviceWaitIdle(nint device);
}
