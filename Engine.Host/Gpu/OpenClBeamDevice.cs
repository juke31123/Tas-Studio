using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal sealed unsafe class OpenClBeamDevice : IDisposable
{
    internal const int TrialsPerAnchor = 512;
    internal const int MaxAnchors = 4;
    private const int PlatformNotFound = -1001;
    private const ulong GpuDevice = 1 << 2;
    private const ulong WriteOnly = 1 << 1, ReadOnly = 1 << 2;
    private const uint DeviceName = 0x102B, BuildLog = 0x1183;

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

    private IntPtr _context, _queue, _program, _kernel, _input, _output;
    internal string Name { get; private set; } = "OpenCL GPU";

    internal static OpenClBeamDevice Open()
    {
        int errorCode = clGetPlatformIDs(0, null, out uint count);
        if (errorCode == PlatformNotFound || (errorCode == 0 && count == 0))
            throw new InvalidOperationException("No OpenCL platform is available.");
        Check(errorCode, "find OpenCL platforms");
        var platforms = new IntPtr[count];
        fixed (IntPtr* ids = platforms)
            Check(clGetPlatformIDs(count, ids, out _), "list OpenCL platforms");
        Exception lastError = null;
        foreach (var platform in platforms)
        {
            if (clGetDeviceIDs(platform, GpuDevice, 0, null, out uint devices) != 0 || devices == 0) continue;
            var gpuIds = new IntPtr[devices];
            fixed (IntPtr* ids = gpuIds)
                Check(clGetDeviceIDs(platform, GpuDevice, devices, ids, out _), "list OpenCL GPUs");
            foreach (var id in gpuIds)
            {
                var gpu = new OpenClBeamDevice();
                try { gpu.Initialize(id); gpu.CheckDispatch(); return gpu; }
                catch (InvalidOperationException error) { gpu.Dispose(); lastError = error; }
            }
        }
        throw new InvalidOperationException(lastError?.Message ?? "No OpenCL GPU is available.", lastError);
    }

    private void Initialize(IntPtr device)
    {
        byte* name = stackalloc byte[256];
        Name = clGetDeviceInfo(device, DeviceName, 256, name, null) == 0
            ? (Marshal.PtrToStringAnsi((IntPtr)name) ?? "OpenCL GPU") : "OpenCL GPU";
        _context = clCreateContext(null, 1, &device, IntPtr.Zero, IntPtr.Zero, out int error);
        Check(error, "create the GPU context");
        _queue = clCreateCommandQueue(_context, device, 0, out error);
        Check(error, "create the GPU queue");
        using var source = typeof(OpenClBeamDevice).Assembly.GetManifestResourceStream("TasStudio.BeamScreen.cl")
            ?? throw new InvalidOperationException("The Beam GPU kernel is missing from this build.");
        using var reader = new StreamReader(source);
        byte[] text = Encoding.UTF8.GetBytes(reader.ReadToEnd());
        fixed (byte* bytes = text)
        {
            byte* input = bytes;
            UIntPtr size = (UIntPtr)text.Length;
            _program = clCreateProgramWithSource(_context, 1, &input, &size, out error);
        }
        Check(error, "load the Beam GPU kernel");
        error = clBuildProgram(_program, 1, &device, "-cl-std=CL1.2", IntPtr.Zero, IntPtr.Zero);
        if (error != 0)
        {
            byte[] log = new byte[8192];
            fixed (byte* buffer = log)
                if (clGetProgramBuildInfo(_program, device, BuildLog, (UIntPtr)log.Length, buffer, null) == 0)
                    throw new InvalidOperationException("Beam GPU kernel failed to build. " + Encoding.UTF8.GetString(log).TrimEnd('\0', '\r', '\n'));
            Check(error, "compile the Beam GPU kernel");
        }
        _kernel = clCreateKernel(_program, "screen_beam", out error);
        Check(error, "open the Beam GPU kernel");
        _input = clCreateBuffer(_context, ReadOnly, (UIntPtr)(MaxAnchors * sizeof(Anchor)), IntPtr.Zero, out error);
        Check(error, "allocate the GPU input buffer");
        _output = clCreateBuffer(_context, WriteOnly, (UIntPtr)(MaxAnchors * TrialsPerAnchor * sizeof(Trial)), IntPtr.Zero, out error);
        Check(error, "allocate the GPU result buffer");
        IntPtr inputBuffer = _input, outputBuffer = _output;
        Check(clSetKernelArg(_kernel, 0, (UIntPtr)IntPtr.Size, &inputBuffer), "bind GPU inputs");
        Check(clSetKernelArg(_kernel, 1, (UIntPtr)IntPtr.Size, &outputBuffer), "bind GPU results");
    }

    internal void Screen(Anchor[] anchors, Settings settings, Trial[] results)
    {
        uint count = (uint)(anchors.Length * TrialsPerAnchor);
        fixed (Anchor* input = anchors)
            Check(clEnqueueWriteBuffer(_queue, _input, 1, UIntPtr.Zero, (UIntPtr)(anchors.Length * sizeof(Anchor)),
                input, 0, IntPtr.Zero, IntPtr.Zero), "upload the Beam batch");
        Check(clSetKernelArg(_kernel, 2, (UIntPtr)sizeof(Settings), &settings), "set Beam movement settings");
        UIntPtr global = (UIntPtr)count;
        Check(clEnqueueNDRangeKernel(_queue, _kernel, 1, null, &global, null, 0, IntPtr.Zero, IntPtr.Zero), "run the Beam GPU batch");
        fixed (Trial* output = results)
            Check(clEnqueueReadBuffer(_queue, _output, 1, UIntPtr.Zero, (UIntPtr)(count * sizeof(Trial)),
                output, 0, IntPtr.Zero, IntPtr.Zero), "read the Beam GPU shortlist scores");
    }

    private void CheckDispatch()
    {
        var anchors = new[] { new Anchor { TargetX = 256, Scale = 1, Frames = 4, Flags = 5, Previous = 4 } };
        var settings = new Settings
        {
            FrameDelta = 1f / 60, RunSpeed = 460, Acceleration = 60, Jump = 805, AirJump = 700,
            Gravity = 27, MaxFall = 800, DashSpeed = 1670, DashTicks = 10, Abilities = 1, Seed = 1
        };
        var trials = new Trial[TrialsPerAnchor];
        Screen(anchors, settings, trials);
        foreach (var trial in trials)
            if (!float.IsFinite(trial.Score) || trial.Score <= 0 || trial.FirstLength <= 0 ||
                trial.SecondLength < 0 || trial.ThirdLength < 0 || trial.FirstLength + trial.SecondLength + trial.ThirdLength > 4)
                throw new InvalidOperationException("The OpenCL GPU returned invalid Beam test results.");
    }

    private static void Check(int error, string operation)
    {
        if (error != 0) throw new InvalidOperationException("Could not " + operation + " (OpenCL " + error + ").");
    }

    public void Dispose()
    {
        if (_output != IntPtr.Zero) clReleaseMemObject(_output);
        if (_input != IntPtr.Zero) clReleaseMemObject(_input);
        if (_kernel != IntPtr.Zero) clReleaseKernel(_kernel);
        if (_program != IntPtr.Zero) clReleaseProgram(_program);
        if (_queue != IntPtr.Zero) clReleaseCommandQueue(_queue);
        if (_context != IntPtr.Zero) clReleaseContext(_context);
        _output = _input = _kernel = _program = _queue = _context = IntPtr.Zero;
    }

    [DllImport("OpenCL.dll")] private static extern int clGetPlatformIDs(uint count, IntPtr* platforms, out uint total);
    [DllImport("OpenCL.dll")] private static extern int clGetDeviceIDs(IntPtr platform, ulong type, uint count, IntPtr* devices, out uint total);
    [DllImport("OpenCL.dll")] private static extern int clGetDeviceInfo(IntPtr device, uint name, UIntPtr size, void* value, UIntPtr* written);
    [DllImport("OpenCL.dll")] private static extern IntPtr clCreateContext(IntPtr* properties, uint count, IntPtr* devices, IntPtr notify, IntPtr user, out int error);
    [DllImport("OpenCL.dll")] private static extern IntPtr clCreateCommandQueue(IntPtr context, IntPtr device, ulong properties, out int error);
    [DllImport("OpenCL.dll")] private static extern IntPtr clCreateProgramWithSource(IntPtr context, uint count, byte** strings, UIntPtr* lengths, out int error);
    [DllImport("OpenCL.dll")] private static extern int clBuildProgram(IntPtr program, uint count, IntPtr* devices, [MarshalAs(UnmanagedType.LPStr)] string options, IntPtr notify, IntPtr user);
    [DllImport("OpenCL.dll")] private static extern int clGetProgramBuildInfo(IntPtr program, IntPtr device, uint name, UIntPtr size, void* value, UIntPtr* written);
    [DllImport("OpenCL.dll")] private static extern IntPtr clCreateKernel(IntPtr program, [MarshalAs(UnmanagedType.LPStr)] string name, out int error);
    [DllImport("OpenCL.dll")] private static extern IntPtr clCreateBuffer(IntPtr context, ulong flags, UIntPtr size, IntPtr host, out int error);
    [DllImport("OpenCL.dll")] private static extern int clSetKernelArg(IntPtr kernel, uint index, UIntPtr size, void* value);
    [DllImport("OpenCL.dll")] private static extern int clEnqueueWriteBuffer(IntPtr queue, IntPtr buffer, uint blocking, UIntPtr offset, UIntPtr size, void* data, uint eventCount, IntPtr events, IntPtr done);
    [DllImport("OpenCL.dll")] private static extern int clEnqueueReadBuffer(IntPtr queue, IntPtr buffer, uint blocking, UIntPtr offset, UIntPtr size, void* data, uint eventCount, IntPtr events, IntPtr done);
    [DllImport("OpenCL.dll")] private static extern int clEnqueueNDRangeKernel(IntPtr queue, IntPtr kernel, uint dimensions, UIntPtr* offset, UIntPtr* global, UIntPtr* local, uint eventCount, IntPtr events, IntPtr done);
    [DllImport("OpenCL.dll")] private static extern int clReleaseMemObject(IntPtr memory);
    [DllImport("OpenCL.dll")] private static extern int clReleaseKernel(IntPtr kernel);
    [DllImport("OpenCL.dll")] private static extern int clReleaseProgram(IntPtr program);
    [DllImport("OpenCL.dll")] private static extern int clReleaseCommandQueue(IntPtr queue);
    [DllImport("OpenCL.dll")] private static extern int clReleaseContext(IntPtr context);
}
