#nullable enable
using System;
using System.Text.Json;

internal static class GpuCheckCommand
{
    internal static int Run(string? backend)
    {
        try
        {
            using var device = BeamGpuDevice.Open(backend);
            bool searchSupported = false;
            string searchMessage = "GPU Search requires Vulkan.";
            if (device is VulkanBeamDevice)
            {
                try { searchMessage = VulkanBeamDevice.ProbeSearch(); searchSupported = true; }
                catch (Exception e) when (BeamGpuDevice.DriverFailure(e)) { searchMessage = e.Message.Split('\r', '\n')[0]; }
            }
            Console.WriteLine(JsonSerializer.Serialize(new { Supported = true, Message = device.Name,
                SearchSupported = searchSupported, SearchMessage = searchMessage }));
            return 0;
        }
        catch (Exception error) when (BeamGpuDevice.DriverFailure(error))
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Supported = false, Message = error.Message.Split('\r', '\n')[0] }));
            return 1;
        }
    }
}
