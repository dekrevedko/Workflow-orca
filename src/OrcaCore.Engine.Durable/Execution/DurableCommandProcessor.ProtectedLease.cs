using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;

namespace OrcaCore.Engine.Durable.Execution;

internal interface IProtectedLeaseCloser
{
    Task<Option<ResourcePoolReleaseEvidence>> CloseProtectedLeaseAsync(
        ExecutionGrant grant, DurableOwnedObligationState obligation, IReadOnlyList<ResourcePoolTicket> original,
        StreamVersion expectedVersion, DateTimeOffset now, CancellationToken token);
}

internal sealed partial class DurableCommandProcessor
{
    internal Task<Option<ResourcePoolReleaseEvidence>> CloseProtectedLeaseAsync(
        InstanceId instance, DurableOwnedObligationState obligation, IReadOnlyList<ResourcePoolTicket> original,
        StreamVersion expectedVersion, DateTimeOffset now, CancellationToken token)
    {
        if (resourcePoolStore is not IProtectedLeaseCloser closer ||
            DurableInstanceOwner.For(instance) is not { Retired: false } owner ||
            obligation.Settlement is not { Purpose: "Close" } intent || intent.IntentId == Guid.Empty ||
            intent.Store == Guid.Empty || intent.Position >= expectedVersion.Value ||
            !DurableLeaseGrantAuthority.IsCompleteGroup(instance, obligation, original))
            return Task.FromResult(Option<ResourcePoolReleaseEvidence>.None);
        return closer.CloseProtectedLeaseAsync(owner.Grant, obligation, original, expectedVersion, now, token);
    }

    // Control, timeout, ordinary return and structural failure all use the same
    // bounded receipt check. The provider probes before attempting a mutation,
    // including after the fast retry budget has been exhausted.
    internal async Task<ResourcePoolReleaseEvidence?> CheckDispositionAsync(
        InstanceId instance, DurableOwnedObligationState lease, IReadOnlyList<ResourcePoolTicket> tickets,
        StreamVersion version, bool validPosition, CancellationToken token)
    {
        if (lease.Settlement is not { } intent || runtime.Authority is not { } authority ||
            DurableInstanceOwner.For(instance) is not { Retired: false } owner) return null;
        var (check, now) = await authority.UpdateAuthorityAsync(instance.Value, (row, time) =>
            (row.Owns(owner.Grant, time) ? row.Settlements.GetValueOrDefault(intent.IntentId) : null,
                row.Floor), token).ConfigureAwait(false);
        if (check is null || check.Due > now) return null;

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var reason = "invalid-intent";
        if (validPosition && check.Store == intent.Store && lease.LeasePhase is "Held" or "ReviewMarked" &&
            lease.ProtectedEffects is not { PendingExternalWork.Length: > 0 })
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var receipt = await CloseProtectedLeaseAsync(instance, lease, tickets, version, now, budget.Token)
                    .ConfigureAwait(false);
                if (receipt.HasValue && receipt.Value.ConfirmationId is null &&
                    DurableResourceLeaseRecovery.MatchesRelease(instance, lease, tickets, receipt.Value))
                {
                    owner.VerifiedSettlements[intent.IntentId] = check.Revision;
                    ProtectedSettlementTelemetry.Record(EventStore, "released", check.Revision, now - intent.ElectedAt, started);
                    return receipt.Value;
                }
                reason = "unverified-receipt";
            }
            catch (Exception error) when (!token.IsCancellationRequested &&
                error is OperationCanceledException or TimeoutException or System.Data.Common.DbException or IOException)
            {
                reason = "unavailable";
            }
        }
        var changed = await authority.UpdateAuthorityAsync(instance.Value, (row, time) =>
            row.DeferSettlement(owner.Grant, intent.IntentId, check, time, reason), token).ConfigureAwait(false);
        if (changed) ProtectedSettlementTelemetry.Record(EventStore, reason, check.Revision, now - intent.ElectedAt, started);
        return null;
    }
}
