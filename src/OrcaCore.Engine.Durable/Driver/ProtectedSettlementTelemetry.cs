using System.Diagnostics;
using System.Diagnostics.Metrics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal static class ProtectedSettlementTelemetry
{
    private static readonly Counter<long> Attempts = OrcaCoreDurableDiagnostics.Meter
        .CreateCounter<long>("orca.resource_pool.settlement.checks");
    private static readonly Histogram<double> Duration = OrcaCoreDurableDiagnostics.Meter
        .CreateHistogram<double>("orca.resource_pool.settlement.age", "s");
    private static readonly Histogram<double> Latency = OrcaCoreDurableDiagnostics.Meter
        .CreateHistogram<double>("orca.resource_pool.settlement.duration", "s");
    private static readonly Gauge<long> Pending = OrcaCoreDurableDiagnostics.Meter
        .CreateGauge<long>("orca.resource_pool.settlement.pending");
    private static readonly Gauge<double> Oldest = OrcaCoreDurableDiagnostics.Meter
        .CreateGauge<double>("orca.resource_pool.settlement.oldest", "s");

    private static string Provider(object store) => DurableCommandTelemetry.ProviderName(store) switch
    {
        "PostgreSql" => "postgresql",
        "SqlServer" => "sqlserver",
        "InMemory" => "inmemory",
        _ => "other"
    };

    internal static void Record(object store, string reason, long revision, TimeSpan age, long started)
    {
        var tags = new TagList
        {
            { "provider", Provider(store) }, { "purpose", "close" }, { "reason", reason },
            { "result", reason == "released" ? "released" : "deferred" },
            { "mode", revision >= 4 ? "probe" : "repair" }
        };
        Attempts.Add(1, tags);
        var elapsed = Stopwatch.GetElapsedTime(started);
        Latency.Record(elapsed.TotalSeconds, tags);
        Duration.Record(Math.Max(0, (age + elapsed).TotalSeconds), tags);
    }

    internal static List<(string State, DateTimeOffset? Since)> Observe(InstanceAuthority row,
        DurableExecutionEnvelopeV2? envelope, IReadOnlyList<ResourcePoolTicket> tickets)
    {
        var duties = new List<(string, DateTimeOffset?)>();
        if (row.EvidenceCheckAt is not null)
            duties.Add(("blocked", row.SettlementHistory.LastOrDefault(a =>
                a.Reason == "checkpoint-evidence" && a.Outcome == "blocked")?.At ?? row.Floor));
        foreach (var (id, duty) in row.Settlements)
        {
            var start = row.SettlementHistory.FirstOrDefault(a => a.Intent == id)?.At ?? duty.Due;
            duties.Add((duty.Reason is null ? "pending" : "blocked", start));
        }
        foreach (var body in row.Activity.Values.Where(a => a.Dispatch.Protected && a.Returned is null))
            duties.Add(("physical", body.AdmittedAt));
        if (envelope is null) return duties;
        foreach (var lease in envelope.OwnedObligations.Where(o => o.Kind == DurableOwnedObligationKind.Resource))
        {
            if (lease.LeasePhase is "Released" or "CancelledBeforeGrant") continue;
            if (lease.LeasePhase == "Quarantined") duties.Add(("quarantined", lease.LeaseQuarantinedAt));
            if (lease.LeasePhase != "AmbiguousHeld" && lease.ProtectedEffects is not { PendingExternalWork.Length: > 0 })
                continue;
            var since = lease.ProtectedEffects?.PendingExternalWork
                .Select(o => row.Activity.GetValueOrDefault(o.Dispatch.DispatchId)?.AdmittedAt).Min();
            duties.Add(("external", since ?? tickets.Where(t => t.HolderKey == lease.HolderKey)
                .Select(t => (DateTimeOffset?)t.AcquiredAt).Min() ?? lease.LeaseQuarantinedAt));
        }
        return duties;
    }

    // Refresh on the existing operational sweep. Publish explicit zeroes so
    // the last resolved duty does not remain visible indefinitely.
    internal static void Refresh(object store, List<(string State, DateTimeOffset? Since)> duties)
    {
        var provider = Provider(store);
        var now = DateTimeOffset.UtcNow;
        foreach (var state in new[] { "pending", "blocked", "physical", "external", "quarantined" })
        {
            var tags = new TagList
            {
                { "provider", provider }, { "reason", state },
                { "purpose", state == "quarantined" ? "confirm" : "close" }
            };
            Pending.Record(duties.LongCount(d => d.State == state), tags);
            var oldest = duties.Where(d => d.State == state).Min(d => d.Since);
            Oldest.Record(oldest is null ? 0 : Math.Max(0, (now - oldest.Value).TotalSeconds), tags);
        }
    }
}
