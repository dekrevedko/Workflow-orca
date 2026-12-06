using System.Diagnostics;

internal sealed class Worker : IDisposable
{
    private readonly Process process;

    private Worker(Process process) => this.process = process;

    internal int Pid => process.Id;
    internal bool Alive => !process.HasExited;

    internal static async Task<Worker> StartAsync(string schema, CancellationToken token)
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Apphost path unavailable.");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true
        };
        start.ArgumentList.Add("--worker");
        start.ArgumentList.Add(schema);
        var process = Process.Start(start) ?? throw new InvalidOperationException("Worker launch failed.");
        var worker = new Worker(process);
        try
        {
            var ready = await process.StandardOutput.ReadLineAsync(token);
            if (ready != $"PILOT WORKER READY {worker.Pid}" || !worker.Alive)
                throw new InvalidOperationException($"Worker {worker.Pid} failed its readiness handoff.");
            return worker;
        }
        catch
        {
            worker.Dispose();
            throw;
        }
    }

    internal async Task KillAsync(CancellationToken token)
    {
        if (!Alive)
            throw new InvalidOperationException($"Worker {Pid} exited before the crash cut.");
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync(token);
    }

    internal async Task StopAsync(CancellationToken token)
    {
        if (!Alive)
            throw new InvalidOperationException($"Worker {Pid} exited before graceful stop.");
        await process.StandardInput.WriteLineAsync("stop");
        await process.StandardInput.FlushAsync(token);
        await process.WaitForExitAsync(token);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Worker {Pid} stopped with exit code {process.ExitCode}.");
    }

    public void Dispose()
    {
        try
        {
            if (Alive)
                process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        finally
        {
            process.Dispose();
        }
    }
}
