using System.Diagnostics;
using System.Text.Json;

internal sealed class Worker(Process process) : IDisposable
{
    internal int Pid => process.Id;
    internal object Memory()
    {
        process.Refresh();
        return new { pid = Pid, workingSet = process.WorkingSet64, privateBytes = process.PrivateMemorySize64 };
    }

    internal bool Alive => !process.HasExited;

    internal static async Task<Worker> StartAsync(string connection, CancellationToken token)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("Apphost path unavailable."))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--worker");
        start.Environment["ORCA_V1_WORKER_CONNECTION"] = connection;
        var worker = new Worker(Process.Start(start) ?? throw new InvalidOperationException("Worker launch failed."));
        try
        {
            var ready = await worker.ReadAsync(token);
            Pilot.Require(ready == $"READY {worker.Pid}" && worker.Alive, $"Worker {worker.Pid} failed readiness.");
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    internal async Task WatchAsync(IEnumerable<string> ids, CancellationToken token)
    {
        await SendAsync($"watch {string.Join(',', ids)}", token);
        Pilot.Require(await ReadAsync(token) == "WATCHING", "Worker did not accept the observation group.");
    }

    internal async Task<Observation[]> CollectAsync(CancellationToken token)
    {
        await SendAsync("collect", token);
        return JsonSerializer.Deserialize<Observation[]>(await ReadAsync(token))
            ?? throw new InvalidOperationException("Missing worker observations.");
    }

    internal async Task ConfirmAsync(string key, int number, CancellationToken token)
    {
        await SendAsync($"confirm {number} {key}", token);
        Pilot.Require(await ReadAsync(token) == $"CONFIRMED {number}", "Worker did not confirm the fenced body.");
    }

    internal async Task StopAsync(CancellationToken token)
    {
        Pilot.Require(Alive, $"Worker {Pid} exited before its stop boundary.");
        await SendAsync("stop", token);
        await process.WaitForExitAsync(token);
        Pilot.Require(process.ExitCode == 0, $"Worker {Pid} exited with code {process.ExitCode}.");
    }

    private async Task SendAsync(string command, CancellationToken token)
    {
        await process.StandardInput.WriteLineAsync(command.AsMemory(), token);
        await process.StandardInput.FlushAsync(token);
    }

    private async Task<string> ReadAsync(CancellationToken token) => await process.StandardOutput.ReadLineAsync(token)
        ?? throw new InvalidOperationException($"Worker {Pid} exited before producing a response.");

    public void Dispose()
    {
        try
        {
            if (Alive) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        finally { process.Dispose(); }
    }
}
