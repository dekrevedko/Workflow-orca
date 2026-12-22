using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Provider.Abstractions.ResourceGovernance;

// Each store evaluates state-dependent rules under its own gate. Only the caller
// binds confirmations, releases tickets and records the resulting evidence.
internal static class ResourcePoolDecisions
{
    internal static void ValidatePool(ResourcePoolDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentOutOfRangeException.ThrowIfNegative(definition.Capacity);
    }

    internal static void ValidateAcquireRequest(ResourcePoolAcquireRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HolderKey);
        if (request.Requirements.Count == 0)
        {
            throw new ArgumentException("At least one resource requirement is required.", nameof(request));
        }

        foreach (var requirement in request.Requirements)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(requirement.PoolName);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requirement.Count, 0);
        }
    }

    internal static void ValidateConfirmationRequest(ResourcePoolStopConfirmationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.HolderInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HolderKey);
        ArgumentNullException.ThrowIfNull(request.ProtectionToken);
        ArgumentNullException.ThrowIfNull(request.ConfirmationId);
    }

    internal static bool Satisfies(
        IReadOnlyList<ResourcePoolTicket> heldByHolder,
        IReadOnlyList<ResourcePoolRequirement> requirements)
    {
        return heldByHolder.Count > 0 && requirements.All(requirement =>
            HeldUnits(heldByHolder, requirement.PoolName) >= requirement.Count);
    }

    internal static bool CanGrant<TPool>(
        IEnumerable<ResourcePoolRequirement> requirements,
        IReadOnlyList<ResourcePoolTicket> tickets,
        IReadOnlyDictionary<string, TPool> pools,
        Func<TPool, int> capacity)
    {
        foreach (var requirement in requirements)
        {
            var held = HeldUnits(tickets, requirement.PoolName);
            if (capacity(pools[requirement.PoolName]) - held < requirement.Count)
            {
                return false;
            }
        }

        return true;
    }

    private static int HeldUnits(IReadOnlyList<ResourcePoolTicket> tickets, string poolName) =>
        tickets.Where(ticket => string.Equals(ticket.PoolName, poolName, StringComparison.Ordinal))
            .Sum(ticket => ticket.Count);

    internal static string HolderIdentity(InstanceId instanceId, string holderKey) =>
        $"{instanceId}:{holderKey}";

    internal static ResourcePoolStopConfirmationStatus DecideConfirmation(
        ResourcePoolStopConfirmationRequest request,
        IReadOnlyDictionary<string, string> confirmationBindings,
        IReadOnlyList<ResourcePoolReleaseEvidence> releaseEvidence,
        IReadOnlyList<ResourcePoolTicket> tickets,
        IReadOnlyDictionary<string, LeaseProtectionToken> protectionTokens)
    {
        if (confirmationBindings.TryGetValue(
                request.ConfirmationId.Value,
                out var boundToken))
        {
            return string.Equals(
                boundToken,
                request.ProtectionToken.Value,
                StringComparison.Ordinal)
                ? ResourcePoolStopConfirmationStatus.AlreadyConfirmed
                : ResourcePoolStopConfirmationStatus.ConfirmationConflict;
        }

        var prior = releaseEvidence.LastOrDefault(candidate =>
            candidate.ProtectionToken?.Equals(request.ProtectionToken) == true);
        if (prior?.ConfirmationId is not null)
        {
            return ResourcePoolStopConfirmationStatus.AlreadyConfirmed;
        }

        if (prior is not null)
        {
            return ResourcePoolStopConfirmationStatus.TokenNotFound;
        }

        var held = tickets.Any(ticket =>
            ticket.HolderInstanceId.Equals(request.HolderInstanceId) &&
            string.Equals(ticket.HolderKey, request.HolderKey, StringComparison.Ordinal));
        if (!held ||
            !protectionTokens.TryGetValue(
                HolderIdentity(request.HolderInstanceId, request.HolderKey),
                out var expectedToken) ||
            !expectedToken.Equals(request.ProtectionToken))
        {
            return ResourcePoolStopConfirmationStatus.TokenNotFound;
        }

        return ResourcePoolStopConfirmationStatus.Released;
    }
}
