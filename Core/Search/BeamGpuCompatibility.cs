using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace Igtap.Tas.Core.Search
{
    internal sealed class BeamGpuCompatibility : IDisposable
    {
        private sealed class Report
        {
            public bool Supported { get; set; }
            public bool SearchSupported { get; set; }
            public string SearchMessage { get; set; } = "";
            public string Message { get; set; } = "";
        }

        private string _executable;
        private CancellationTokenSource _cancellation;
        private Task<Report> _check;

        private Report Result => _check?.Status == TaskStatus.RanToCompletion ? _check.Result : null;
        internal bool Supported => Result?.Supported == true;
        internal bool SearchSupported => Supported && Result.SearchSupported;
        internal bool Pending => _check != null && !_check.IsCompleted;
        internal string Status
        {
            get
            {
                var result = Result;
                if (result != null)
                    return result.Supported ? result.Message + (result.SearchSupported || string.IsNullOrEmpty(result.SearchMessage)
                        ? "" : " | " + result.SearchMessage) : "Unavailable. " + result.Message;
                return _check == null ? "Waiting to check this PC." : "Checking Vulkan and OpenCL support.";
            }
        }

        internal void Check(string executable)
        {
            if (_check != null && string.Equals(_executable, executable, StringComparison.OrdinalIgnoreCase)) return;
            Dispose();
            _executable = executable;
            _cancellation = new CancellationTokenSource();
            var token = _cancellation.Token;
            _check = Task.Run(() => RunCheck(executable, token));
        }

        private static Report RunCheck(string executable, CancellationToken token)
        {
            if (string.IsNullOrEmpty(executable) || !File.Exists(executable))
                return new Report { Message = "The search worker is missing." };
            try
            {
                token.ThrowIfCancellationRequested();
                using var process = new Process { StartInfo = new ProcessStartInfo {
                    FileName = executable, Arguments = "gpu-check", WorkingDirectory = Path.GetDirectoryName(executable),
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
                } };
                if (!process.Start()) return new Report { Message = "The GPU check could not start." };
                var output = process.StandardOutput.ReadToEndAsync();
                var clock = Stopwatch.StartNew();
                try
                {
                    while (!process.WaitForExit(100))
                    {
                        token.ThrowIfCancellationRequested();
                        if (clock.Elapsed.TotalSeconds >= 15) return new Report { Message = "The GPU check timed out." };
                    }
                    var report = JsonConvert.DeserializeObject<Report>(output.GetAwaiter().GetResult(), SearchFiles.Settings);
                    if (report != null && !string.IsNullOrWhiteSpace(report.Message) &&
                        (process.ExitCode == 0) == report.Supported)
                        return report;
                    return new Report { Message = "The search worker did not report a compatible GPU." };
                }
                finally
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                        process.WaitForExit(1000);
                    }
                }
            }
            catch (Exception error) when (error is JsonException || error is IOException || error is InvalidOperationException ||
                error is UnauthorizedAccessException || error is Win32Exception || error is OperationCanceledException)
            {
                return new Report { Message = "The GPU check could not run. " + error.Message };
            }
        }

        public void Dispose()
        {
            _cancellation?.Cancel();
            _cancellation?.Dispose();
            _cancellation = null;
            _check = null;
        }
    }
}
