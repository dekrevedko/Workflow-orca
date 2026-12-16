using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;

namespace CommitRecovery;

internal enum Boundary { Before, Staged, After }
internal sealed record Request(string Provider, string Connection, int Target, Boundary Phase);
internal sealed record Cut(InstanceId Id, List<Write> Writes, List<Attempt> Attempts);

internal static class Crash
{
    internal static async Task ChildAsync(CancellationToken token)
    {
        var request = JsonSerializer.Deserialize<Request>((await Console.In.ReadLineAsync(token))!)!;
        await using var services = Database.Open(request.Provider, request.Connection);
        var writes = new List<Write>();
        Worker? active = null;
        using var child = new Worker(services.GetRequiredService<IWorkflowEventStore>())
        {
            Writes = writes,
            Boundary = async (batch, after, ct) =>
            {
                if (batch.ExpectedVersion.Value == 0 || after != (request.Phase == Boundary.After)) return;
                var pending = Write.From(batch, request.Phase == Boundary.Staged ? 4 : after ? 3 : 2);
                if (pending.Version != request.Target) return;
                if (after) writes[^1] = pending;
                else writes.Add(pending);
                Console.WriteLine(JsonSerializer.Serialize(new Cut(batch.StreamId.InstanceId, writes, active!.Attempts)));
                await Console.Out.FlushAsync(ct);
                if (request.Phase == Boundary.Staged)
                {
                    if (await Console.In.ReadLineAsync(token) != "append") throw new InvalidDataException();
                    return;
                }
                // No acknowledgement can reach the driver while the controller stops this process.
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        active = child;
        try { await child.StartAsync(token); }
        catch (Exception) when (request.Phase == Boundary.Staged)
        {
            // The controller kills the database while AppendAsync is blocked.
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw;
        }
        throw new InvalidDataException("Worker exited without reaching the requested boundary");
    }

    internal static async Task<Cut> StopWorkerAsync(Request request,
        Func<Cut, StreamWriter, Task> observe, CancellationToken token)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { Assembly.GetExecutingAssembly().Location, "--child" },
            RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
        };
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not launch worker");
        try
        {
            await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));

            var line = await child.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromMinutes(1), token);
            var cut = JsonSerializer.Deserialize<Cut>(line ?? throw new EndOfStreamException())!;
            if (child.HasExited || cut.Writes[^1].Version != request.Target ||
                cut.Writes[^1].Result != (request.Phase switch { Boundary.Before => 2, Boundary.After => 3, _ => 4 }))
                throw new InvalidDataException("Worker missed its boundary");
            await observe(cut, child.StandardInput);
            return cut;
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (child.ExitCode == 0) throw new InvalidDataException("Worker stopped normally");
        }
    }
}
