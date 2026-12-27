using System;
using System.Text.Json;

internal static class GpuCheckCommand
{
    internal static int Run()
    {
        try
        {
            using var device = OpenClBeamDevice.Open();
            Console.WriteLine(JsonSerializer.Serialize(new { Supported = true, Message = device.Name }));
            return 0;
        }
        catch (Exception error) when (error is InvalidOperationException || error is DllNotFoundException ||
            error is EntryPointNotFoundException || error is BadImageFormatException)
        {
            Console.WriteLine(JsonSerializer.Serialize(new { Supported = false, Message = error.Message.Split('\r', '\n')[0] }));
            return 1;
        }
    }
}
