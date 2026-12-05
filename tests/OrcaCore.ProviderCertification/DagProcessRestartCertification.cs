using System.Diagnostics;
using System.Text;
using AwesomeAssertions;

namespace OrcaCore.ProviderCertification;

public static class DagProcessRestartCertification
{
    public static Task RunAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["create", "incompatible", "cancel", "inspect-cancel"], token);

    public static Task RunMixedOutboxAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["mixed-seed", "mixed-resume", "mixed-inspect"], token);

    public static Task RunDiamondAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["diamond-seed", "diamond-resume"], token);

    public static Task RunResourceBudgetAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["resource-budget"], token, phaseTimeout: TimeSpan.FromMinutes(3));

    public static Task RunUnlabelledJobAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["companion-label-cut", "companion-reconcile"], token, "companion-label-cut",
            TimeSpan.FromMinutes(3));

    public static Task RunCrashHandoffAsync(string provider, string connection, string schema, bool successfulOutputCommitted, CancellationToken token)
    {
        var cut = successfulOutputCommitted ? "handoff-output-cut" : "handoff-start-cut";
        return RunPhasesAsync(provider, connection, schema, [cut, "handoff-recover"], token, cut);
    }

    public static Task RunReadyCrashAsync(string provider, string connection, string schema, string cut, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, [cut, "ready-recover"], token, cut);

    public static Task RunHealthyHandoffAsync(string provider, string connection, string schema, string cut, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, [cut, "handoff-healthy-recover"], token, cut);

    public static Task RunAddressedObserverCrashAsync(string provider, string connection, string schema, CancellationToken token) =>
        RunPhasesAsync(provider, connection, schema, ["observer-before-addressed-ack", "observer-recover"], token, "observer-before-addressed-ack");

    private static async Task RunPhasesAsync(string provider, string connection, string schema, string[] phases, CancellationToken token,
        string? crashPhase = null, TimeSpan? phaseTimeout = null)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "OrcaCore.slnx"))) root = root.Parent;
        root.Should().NotBeNull();
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var probe = Path.Combine(root!.FullName, "tests", "OrcaCore.Dag.ProcessProbe", "bin", configuration, "net10.0", "OrcaCore.Dag.ProcessProbe.dll");
        File.Exists(probe).Should().BeTrue("the referenced process fixture must be built");
        var statePath = Path.Combine(Path.GetTempPath(), "dag-restart-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            foreach (var phase in phases)
            {
                var start = new ProcessStartInfo("dotnet")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var argument in new[] { probe, phase, provider, schema, statePath }) start.ArgumentList.Add(argument);
                start.Environment["ORCA_DAG_PROBE_CONNECTION"] = connection;
                using var process = Process.Start(start)!;
                if (phase == crashPhase)
                {
                    await KillAtCutAsync(process, phase, token);
                    continue;
                }
                var output = process.StandardOutput.ReadToEndAsync(token);
                var errors = process.StandardError.ReadToEndAsync(token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(phaseTimeout ?? TimeSpan.FromSeconds(110));
                try { await process.WaitForExitAsync(deadline.Token); }
                catch { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
                process.ExitCode.Should().Be(0, "phase {0}: {1}\n{2}", phase, await output, await errors);
                (await output).Should().Contain("DAG_RESTART_PASS phase=" + phase);
            }
        }
        finally { if (File.Exists(statePath)) File.Delete(statePath); }
    }

    private static async Task KillAtCutAsync(Process process, string phase, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(110));
        var lines = new StringBuilder();
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = ReadOutputAsync();
        var errors = process.StandardError.ReadToEndAsync();
        var exit = process.WaitForExitAsync();
        try
        {
            var completed = await Task.WhenAny(marker.Task, exit).WaitAsync(deadline.Token);
            if (completed == exit && !marker.Task.IsCompleted)
            {
                await output;
                throw new InvalidOperationException($"Phase {phase} exited before its cut marker (exit {process.ExitCode}):\n{lines}\n{await errors}");
            }
            if (process.HasExited)
            {
                await exit;
                await output;
                throw new InvalidOperationException($"Phase {phase} exited before it could be killed (exit {process.ExitCode}):\n{lines}\n{await errors}");
            }
            process.Kill(entireProcessTree: true);
            await exit.WaitAsync(deadline.Token);
            await output;
            await errors;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await output;
            throw new TimeoutException($"Phase {phase} did not reach or exit after its cut within the deadline:\n{lines}\n{await errors}");
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            await output;
            await errors;
        }

        async Task ReadOutputAsync()
        {
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                lines.AppendLine(line);
                if (line == "DAG_RESTART_CUT phase=" + phase) marker.TrySetResult();
            }
        }
    }
}
