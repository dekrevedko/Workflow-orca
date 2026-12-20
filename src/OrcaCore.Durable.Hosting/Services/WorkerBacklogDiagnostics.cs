using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Diagnostics;

namespace OrcaCore.Hosting.Services;

// A single worker can describe local compatibility only. Never label a
// time-series with a customer contract, instance, subscription or event ID.
internal sealed class WorkerBacklogDiagnostics(IWorkflowEventStore events, DurableDefinitionRegistry registry,
    TimeProvider time, ILogger<WorkerBacklogDiagnostics>? logger = null)
{
    private const int Limit = 128;
    private static readonly Gauge<long> Pending = OrcaCoreDurableDiagnostics.Meter.CreateGauge<long>(
        "orca.worker.pending", "{obligations}");
    private static readonly Gauge<double> Oldest = OrcaCoreDurableDiagnostics.Meter.CreateGauge<double>(
        "orca.worker.oldest_age", "s");
    private DateTimeOffset next;

    internal OutboxClaimRequest ForWorker(OutboxClaimRequest request) =>
        request with { Capabilities = registry.Capabilities };

    internal Task<IReadOnlyList<WorkerBacklog>> QueryAsync(int limit, CancellationToken token)
    {
        if (limit is < 0 or > Limit) throw new ArgumentOutOfRangeException(nameof(limit));
        if (events is not IWorkerBacklog view || registry.Capabilities is not { } capabilities)
            throw new NotSupportedException("Worker backlog diagnostics require a configured provider.");
        return view.ReadBacklogAsync(capabilities, limit, token);
    }

    internal async Task ObserveAsync(CancellationToken token)
    {
        if (!Pending.Enabled && !Oldest.Enabled) return;
        var now = time.GetUtcNow();
        if (now < next) return;
        next = now.AddSeconds(15);
        try
        {
            var rows = await QueryAsync(0, token).ConfigureAwait(false);
            foreach (var lane in new[] { OutboxKinds.Continue, "start", "publish", "subscription" })
            foreach (var eligible in new[] { true, false })
            {
                var items = rows.Where(x => x.Lane == lane && x.Eligible == eligible).ToArray();
                var tags = new KeyValuePair<string, object?>[]
                {
                    new("lane", lane), new("reason", eligible ? "eligible" : "local-capability")
                };
                Pending.Record(items.Sum(x => x.Pending), tags);
                var oldest = items.Select(x => x.Oldest).Min();
                Oldest.Record(oldest.HasValue ? Math.Max(0, (now - oldest.Value).TotalSeconds) : 0, tags);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            logger?.LogWarning("Worker backlog observation failed ({ErrorType}).", error.GetType().Name);
        }
    }
}
