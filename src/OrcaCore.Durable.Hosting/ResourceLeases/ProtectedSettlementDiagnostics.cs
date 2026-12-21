using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Hosting.ResourceLeases;

/// <summary>Derive the operator identity and permission from the authenticated session for each request.
/// Return an empty actor for an anonymous request. Unconfigured access is denied.</summary>
public interface IProtectedSettlementAuthorization
{
    ValueTask<(Guid Actor, bool Allowed)> AuthorizeAsync(Guid store, InstanceId instance,
        CancellationToken cancellationToken);
}

/// <summary>One redacted transition. The actor identifies an authenticated operator or the responsible runtime boot.
/// The intent is empty for an instance-wide inspection or integrity check.</summary>
public sealed record ProtectedSettlementTransition(Guid Intent, Guid Actor, DateTimeOffset At, long PreviousRevision,
    long Revision, string Reason, string Outcome, DateTimeOffset? NextCheck);

/// <summary>Inspects retained repair transitions for one workflow without returning business data.</summary>
public interface IProtectedSettlementDiagnostics
{
    ValueTask<IReadOnlyList<ProtectedSettlementTransition>> InspectAsync(InstanceId instance,
        CancellationToken cancellationToken = default);
}

internal sealed class ProtectedSettlementDiagnostics(DurableCommandProcessor processor,
    IProtectedSettlementAuthorization? authorization = null) : IProtectedSettlementDiagnostics
{
    public async ValueTask<IReadOnlyList<ProtectedSettlementTransition>> InspectAsync(InstanceId instance,
        CancellationToken cancellationToken)
    {
        var authority = processor.Runtime.Authority ?? throw new InvalidOperationException("No durable authority.");
        var catalog = processor.EventStore as IWorkflowContractCatalog;
        var store = catalog?.Incarnation ?? Guid.Empty;
        (Guid Actor, bool Allowed) access = default;
        if (authorization is not null && store != Guid.Empty)
        {
            try
            {
                access = await authorization.AuthorizeAsync(store, instance, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
            {
                // No exception detail or unverified actor enters the audit.
                access = default;
            }
        }

        var result = await authority.UpdateAuthorityAsync(instance.Value, (row, now) =>
        {
            var permitted = access.Allowed && access.Actor != Guid.Empty && row.Store == store &&
                row.Partition == processor.Runtime.Partition && !row.Purged;
            row.SettlementHistory.Add(new SettlementAudit(Guid.Empty, access.Actor, row.Observe(now),
                row.Epoch, row.Epoch, "inspection", permitted ? "read" : "denied"));
            if (!permitted) return null;
            var blocked = row.SettlementHistory.LastOrDefault(a =>
                a.Reason == "checkpoint-evidence" && a.Outcome == "blocked");
            return row.SettlementHistory.Select(a => new ProtectedSettlementTransition(a.Intent, a.Actor,
                a.At, a.From, a.To, a.Reason, a.Outcome, ReferenceEquals(a, blocked) ? row.EvidenceCheckAt :
                row.Settlements.TryGetValue(a.Intent, out var check) && check.Revision == a.To ? check.Due : null))
                .ToArray();
        }, cancellationToken).ConfigureAwait(false);
        return result ?? throw new UnauthorizedAccessException("Protected disposition inspection denied.");
    }
}
