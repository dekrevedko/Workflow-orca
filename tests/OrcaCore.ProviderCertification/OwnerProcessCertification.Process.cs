using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class OwnerProcessCertification
{
    private sealed class Worker : IAsyncDisposable
    {
        private readonly Scenario scenario;
        private readonly Process process;
        private readonly Task<string> output;
        private readonly Task<string> errors;
        private readonly string method;
        private bool suspended;

        internal Worker(Type workerType, string connection, Scenario p)
        {
            scenario = p;
            method = workerType.FullName + ".RunWorker";
            var command = new ProcessStartInfo("dotnet")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { workerType.Assembly.Location, "-explicit", "only", "-method", method,
                         "-xml", p.FileName("result.xml") })
                command.ArgumentList.Add(argument);
            command.Environment[WorkerParameters] = JsonSerializer.Serialize(p);
            command.Environment[WorkerConnection] = connection;
            process = Process.Start(command) ?? throw new InvalidOperationException("Cannot launch owner worker.");
            output = process.StandardOutput.ReadToEndAsync();
            errors = process.StandardError.ReadToEndAsync();
            Assert.NotEqual(Environment.ProcessId, process.Id);
        }

        internal int Id => process.Id;

        internal async Task ExpectAsync(string path, CancellationToken token)
        {
            while (!File.Exists(scenario.FileName(path)))
            {
                if (process.HasExited)
                    throw new InvalidOperationException($"Worker {Id} exited before {path}. {await output} {await errors}");
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
            }
        }

        internal async Task ExpectPassAsync(CancellationToken token)
        {
            await process.WaitForExitAsync(token);
            Assert.True(process.ExitCode == 0, $"Worker failed. {await output} {await errors}");
            Assert.Equal(Id, Read<int>(scenario.FileName("finished")));
            var result = Assert.Single(XDocument.Load(scenario.FileName("result.xml")).Descendants("test"));
            Assert.Equal(method, result.Attribute("type")!.Value + "." + result.Attribute("method")!.Value);
            Assert.Equal("Pass", result.Attribute("result")!.Value);
        }

        // Freeze the entire test child, including the independent heartbeat threads.
        // A file barrier alone cannot exercise process suspension.
        [DllImport("ntdll.dll")]
        private static extern int NtSuspendProcess(IntPtr handle);

        [DllImport("ntdll.dll")]
        private static extern int NtResumeProcess(IntPtr handle);

        internal async Task SuspendAsync(bool freeze, CancellationToken token)
        {
            Assert.NotEqual(suspended, freeze);
            Assert.False(process.HasExited);
            if (OperatingSystem.IsWindows())
                Assert.Equal(0, freeze ? NtSuspendProcess(process.Handle) : NtResumeProcess(process.Handle));
            else
            {
                var command = new ProcessStartInfo("kill") { UseShellExecute = false, CreateNoWindow = true };
                command.ArgumentList.Add(freeze ? "-STOP" : "-CONT");
                command.ArgumentList.Add(Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var signal = Process.Start(command)!;
                await signal.WaitForExitAsync(token);
                Assert.Equal(0, signal.ExitCode);
            }
            suspended = freeze;
        }

        internal async Task KillAsync()
        {
            Assert.False(process.HasExited);
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            Assert.NotEqual(0, process.ExitCode);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!process.HasExited) await KillAsync();
                await File.WriteAllTextAsync(scenario.FileName("worker.stdout"), await output);
                await File.WriteAllTextAsync(scenario.FileName("worker.stderr"), await errors);
            }
            finally { process.Dispose(); }
        }
    }
}
