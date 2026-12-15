using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

// Local test adapter. Read actual live snapshots independently of the scripted notifications.
internal sealed class LocalMonitor : IAsyncDisposable
{
    private readonly CancellationTokenSource stop;
    private readonly Task poll;
    private readonly TaskCompletionSource[] acknowledgements = Enumerable.Range(0, 4)
        .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();

    public LocalMonitor(IDurableResourceLeaseDiagnostics leases, IWorkflowOperationalStore store, CancellationToken ct)
    {
        stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        poll = Observe(leases, store, stop.Token);
    }

    // Quiet startup, quarantine, quarantine resolution, poisoned delivery.
    public async Task WaitFor(int number)
    {
        var ack = acknowledgements[number].Task;
        var done = await Task.WhenAny(ack, poll).WaitAsync(TimeSpan.FromSeconds(15));
        await done;
        if (!ack.IsCompletedSuccessfully) throw new InvalidOperationException("Receiver did not acknowledge transition.");
    }

    private async Task Observe(IDurableResourceLeaseDiagnostics leases, IWorkflowOperationalStore store, CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
            { Timeout = TimeSpan.FromSeconds(3) };
        var port = int.Parse(Environment.GetEnvironmentVariable("ORCA_LOCAL_PORT")!);
        var drill = Guid.Parse(Environment.GetEnvironmentVariable("ORCA_LOCAL_RUN")!).ToString("N");
        var target = new Uri($"http://127.0.0.1:{port}/alerts/{drill}");
        long[] previous = [0, 0];
        var sequence = 0;
        while (!ct.IsCancellationRequested)
        {
            long quarantines = 0;
            await foreach (var row in leases.EnumerateOutstandingAsync(ct))
                if (row.Status == DurableResourceLeaseObligationStatus.Quarantined) quarantines++;
            long[] counts = [quarantines, (await store.GetOperatorStatisticsAsync(ct)).Pressure.ExternalOutboxPoisonedCount];
            if (!acknowledgements[0].Task.IsCompleted)
            {
                if (counts.Any(n => n != 0)) throw new InvalidOperationException("Expected quiet startup.");
                acknowledgements[0].SetResult();
            }
            for (var i = 0; i < counts.Length; i++)
            {
                if (counts[i] == previous[i]) continue;
                var message = new { sequence = ++sequence, signal = i == 0 ? "quarantine" : "poison",
                    status = counts[i] > 0 ? "firing" : "resolved", count = counts[i] };
                for (int attempt = 1; ; attempt++)
                {
                    using var body = new StringContent(JsonSerializer.Serialize(message), Encoding.UTF8, "application/json");
                    using var result = await http.PostAsync(target, body, ct);
                    if (result.StatusCode == System.Net.HttpStatusCode.NoContent) break;
                    if ((int)result.StatusCode != 503 || attempt >= 3)
                        throw new InvalidOperationException("Alert receiver rejected a transition.");
                    await Task.Delay(100, ct);
                }
                previous[i] = counts[i];
                if (sequence >= acknowledgements.Length) throw new InvalidOperationException("Unexpected extra alert.");
                acknowledgements[sequence].SetResult();
            }
            await Task.Delay(75, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await poll; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Dispose(); }
    }
}
