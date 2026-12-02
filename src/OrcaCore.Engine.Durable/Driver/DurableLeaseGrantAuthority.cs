using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Driver;

internal static class DurableLeaseGrantAuthority
{
    internal static bool IsCompleteGroup(InstanceId instance, DurableOwnedObligationState lease,
        IReadOnlyList<ResourcePoolTicket> tickets)
    {
        var requirements = lease.LeaseRequirements;
        return requirements.Count > 0 && requirements.All(row => row.Count > 0) &&
            requirements.Select(row => row.PoolName).Distinct(StringComparer.Ordinal).Count() == requirements.Count &&
            tickets.Count > 0 && tickets.Select(row => row.TicketId).Distinct().Count() == tickets.Count &&
            tickets.All(row => row.TicketId != Guid.Empty && row.Count > 0 && row.ProviderGeneration > 0 &&
                row.HolderInstanceId.Equals(instance) && row.HolderKey == lease.HolderKey &&
                row.FiberId?.Value == lease.FiberId && row.ScopeId?.Value == lease.ScopeId &&
                requirements.Any(requirement => requirement.PoolName == row.PoolName)) &&
            requirements.All(requirement => tickets.Where(row => row.PoolName == requirement.PoolName)
                .Sum(row => (long)row.Count) == requirement.Count);
    }

    internal static async Task<ResourcePoolTicket[]> ResolveAsync(IWorkflowEventStore events,
        InstanceId instance, StreamVersion observedW, DurableExecutionEnvelopeV2 envelope,
        DurableOwnedObligationState lease, IReadOnlyList<ResourcePoolTicket> activeTickets, CancellationToken token)
    {
        var active = activeTickets.Where(row => row.HolderKey == lease.HolderKey).ToArray();
        if (IsCompleteGroup(instance, lease, active)) return active;

        // The committed obligation binds token to holder/occurrence. The acquired fact
        // independently supplies membership; neither the lexical cache nor a G receipt does.
        var history = await events.LoadTailAsync(new(instance), StreamVersion.Empty, token).ConfigureAwait(false);
        if (observedW.Value <= 0 || observedW.Value > history.Count) return [];
        var limit = checked((int)observedW.Value);
        var generation = 0;
        var started = false;
        WorkflowResourcePoolAcquiredEvent? original = null;
        for (var index = 0; index < limit; index++)
        {
            var fact = history[index];
            if (!fact.InstanceId.Equals(instance)) return [];
            if (fact is WorkflowStartedEvent)
            {
                if (started || index != 0) return [];
                started = true;
            }
            else if (fact is WorkflowContinuedAsNewEvent continued)
            {
                if (!started || continued.Generation != generation + 1) return [];
                generation = continued.Generation;
            }
            else if (fact is WorkflowResourcePoolAcquiredEvent acquired &&
                generation == envelope.ContinueAsNewGeneration && acquired.HolderKey == lease.HolderKey)
            {
                // Count before checking shape: a malformed competing acquisition is
                // ambiguity, not permission to pick the other matching record.
                if (original is not null) return [];
                original = acquired;
            }
        }
        if (!started || generation != envelope.ContinueAsNewGeneration || original is null ||
            original.FiberId?.Value != lease.FiberId || original.ScopeId?.Value != lease.ScopeId ||
            !IsCompleteGroup(instance, lease, original.Tickets)) return [];
        return original.Tickets.OrderBy(row => row.PoolName, StringComparer.Ordinal).ToArray();
    }

    internal static DurableLeaseTicketState[] Retain(IReadOnlyList<ResourcePoolTicket> tickets) => tickets
        .OrderBy(row => row.PoolName, StringComparer.Ordinal).Select(row => new DurableLeaseTicketState
        {
            TicketId = row.TicketId.ToString("N"), PoolName = row.PoolName, Units = row.Count,
            ProviderGeneration = row.ProviderGeneration, ReviewDeadline = row.ReviewDeadline, ReviewMarked = row.ReviewMarked
        }).ToArray();
}
