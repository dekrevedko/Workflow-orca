using System.Text.Json;
using System.Text.Json.Serialization;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyDocuments
{
    // SerializedResourceGovernanceAggregate owns private V1 contracts in Hosting.
    // Mirror the wire shape here so conversion and authority reconciliation decode it identically.
    internal sealed record GovernanceEnvelope(string Kind, string Operation, GovernanceDocument State);
    internal sealed record GovernanceDocument(PoolDocument[] Pools, TicketDocument[] Tickets,
        WaiterDocument[] Waiters, ExpiredTicketDocument[] ExpiredTickets, ResizeOperationDocument[] ResizeOperations,
        ReleaseEvidenceDocument[] ReleaseEvidence, ConfirmationBindingDocument[] ConfirmationBindings,
        LeaseProofDocument[] ReservationProvenance, LeaseProofDocument[] OwnershipConfirmations);
    internal sealed record PoolDocument(string Name, int CreationCapacity, int CurrentCapacity,
        long? ReviewAfterTicks, long NextProviderGeneration);
    internal sealed record TicketDocument(string TicketId, string PoolName, int Units, string InstanceId, string HolderKey,
        DateTimeOffset AcquiredAt, DateTimeOffset? ExpiresAt, string? FiberOccurrence, string? ScopeOccurrence,
        long ProviderGeneration, DateTimeOffset? ReviewDeadline, bool ReviewMarked, string? ProtectionToken);
    internal sealed record WaiterDocument(string WaiterId, string InstanceId, string HolderKey,
        RequirementDocument[] Requirements, DateTimeOffset RequestedAt, DateTimeOffset? ExpiresAt,
        string? FiberOccurrence, string? ScopeOccurrence, string? ProtectionToken);
    internal sealed record RequirementDocument(string PoolName, int Units);
    internal sealed record ExpiredTicketDocument(string TicketId, DateTimeOffset ExpiredAt);
    internal sealed record ResizeOperationDocument(string OperationId, string PoolName, int Capacity,
        DurableResourcePoolSnapshot? Snapshot = null);
    internal sealed record ReleaseEvidenceDocument(string InstanceId, string HolderKey, string? ProtectionToken,
        DateTimeOffset ReleasedAt, string? ConfirmationId, TicketDocument[] ReleasedTickets,
        JsonElement? Disposition = null, LeaseProofDocument? OriginalGrant = null);
    internal sealed record ConfirmationBindingDocument(string ConfirmationId, string ProtectionToken);
    internal sealed record LeaseProofDocument(string InstanceId, int Generation, string ObligationId,
        string FiberOccurrence, string ScopeOccurrence, string HolderKey, string ProtectionToken,
        long WorkflowVersion, long GovernanceVersion, RequirementDocument[] Requirements, TicketDocument[] Tickets,
        Guid Store);

    private static readonly JsonSerializerOptions AccountingJson = new()
    {
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static GovernanceEnvelope? ParseAccounting(ReadOnlyMemory<byte> bytes)
    {
        // PR-017 permits opaque records outside the hosted aggregate. A hosted envelope
        // must never fall back to opaque bytes on an unknown kind or malformed state.
        if (!bytes.Span.TrimStart(" \t\r\n"u8).StartsWith("{"u8)) return null;
        using var document = JsonDocument.Parse(bytes, Raw);
        if (!document.RootElement.EnumerateObject().Any(p =>
            p.Name.Equals("Kind", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals("State", StringComparison.OrdinalIgnoreCase) ||
            p.Name.Equals("Operation", StringComparison.OrdinalIgnoreCase))) return null;
        var envelope = document.RootElement.Deserialize<GovernanceEnvelope>(AccountingJson)!;
        Require(envelope.Kind == "state-committed" && !string.IsNullOrWhiteSpace(envelope.Operation),
            "Unknown governance record.");
        return envelope;
    }

    private static Guid Identity(string value, string format) =>
        Guid.TryParseExact(value, format, out var id) && id != Guid.Empty
            ? id : throw new InvalidDataException("Invalid governance identity.");

    private static void ValidateAccounting(GovernanceDocument state, long version)
    {
        var pools = state.Pools.ToDictionary(p => p.Name, StringComparer.Ordinal);
        Require(pools.Count != 0 && pools.Values.All(p => !string.IsNullOrWhiteSpace(p.Name) &&
            p.CreationCapacity >= 0 && p.CurrentCapacity > 0 && p.NextProviderGeneration >= 0),
            "Invalid governance pool.");

        var identities = new HashSet<Guid>();
        var generations = new HashSet<(string, long)>();
        void ValidateTicket(TicketDocument ticket)
        {
            var id = ValidateTicketCoordinates(ticket, pools);
            Require(identities.Add(id) && generations.Add((ticket.PoolName, ticket.ProviderGeneration)),
                "Duplicate governance ticket.");
        }
        foreach (var ticket in state.Tickets) ValidateTicket(ticket);
        foreach (var release in state.ReleaseEvidence)
        {
            var owner = Identity(release.InstanceId, "D");
            Require(!string.IsNullOrWhiteSpace(release.HolderKey) &&
                (release.ProtectionToken is null || LeaseProtectionToken.TryParse(release.ProtectionToken, out _)) &&
                (release.ReleasedTickets.Length > 0 || release.ProtectionToken is not null && release.ConfirmationId is null),
                "Invalid governance release evidence.");
            foreach (var ticket in release.ReleasedTickets)
            {
                ValidateTicket(ticket);
                Require(owner == Identity(ticket.InstanceId, "D") && ticket.HolderKey == release.HolderKey &&
                    ticket.ProtectionToken == release.ProtectionToken, "Unbound governance release evidence.");
            }
            if (release.OriginalGrant is { } grant)
            {
                ValidateProof(grant, pools, version);
                Require(SameTickets(grant.Tickets, release.ReleasedTickets), "Release conflicts with original grant.");
            }
        }
        var waiters = new HashSet<Guid>();
        foreach (var waiter in state.Waiters)
        {
            Require(waiters.Add(Identity(waiter.WaiterId, "N")) && !string.IsNullOrWhiteSpace(waiter.HolderKey),
                "Invalid governance waiter.");
            _ = Identity(waiter.InstanceId, "D");
            _ = Requirements(waiter.Requirements, pools);
        }
        var expired = new HashSet<Guid>();
        foreach (var entry in state.ExpiredTickets)
            Require(expired.Add(Identity(entry.TicketId, "N")), "Duplicate governance expiry.");
        var bindings = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in state.ConfirmationBindings)
            Require(!string.IsNullOrWhiteSpace(binding.ConfirmationId) && bindings.Add(binding.ConfirmationId) &&
                !string.IsNullOrWhiteSpace(binding.ProtectionToken), "Invalid governance confirmation.");
        var operations = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in state.ResizeOperations)
        {
            Require(!string.IsNullOrWhiteSpace(operation.OperationId) && operations.Add(operation.OperationId) &&
                operation.Capacity > 0 && pools.ContainsKey(operation.PoolName), "Invalid governance resize.");
            if (operation.Snapshot is { } receipt)
                Require(receipt.Name.Value == operation.PoolName && receipt.ConfiguredCapacity == operation.Capacity &&
                    receipt.ReservedUnits >= 0 && receipt.QueuedRequestCount >= 0 &&
                    receipt.ResizeDebt == Math.Max(0, receipt.ReservedUnits - operation.Capacity),
                    "Invalid governance resize receipt.");
        }

        var origins = state.ReservationProvenance.ToDictionary(p => p.ProtectionToken, StringComparer.Ordinal);
        var confirmations = state.OwnershipConfirmations.ToDictionary(p => p.ProtectionToken, StringComparer.Ordinal);
        var held = state.Tickets.ToLookup(t => t.ProtectionToken);
        foreach (var proof in origins.Values.Concat(confirmations.Values))
        {
            ValidateProof(proof, pools, version);
            Require(SameTickets(proof.Tickets, held[proof.ProtectionToken].ToArray()),
                "Lease proof disagrees with live reservations.");
        }
        foreach (var confirmation in confirmations.Values)
        {
            if (!origins.TryGetValue(confirmation.ProtectionToken, out var origin)) continue;
            Require(origin.Store == confirmation.Store && origin.InstanceId == confirmation.InstanceId &&
                origin.Generation == confirmation.Generation && origin.ObligationId == confirmation.ObligationId &&
                origin.FiberOccurrence == confirmation.FiberOccurrence && origin.ScopeOccurrence == confirmation.ScopeOccurrence &&
                origin.HolderKey == confirmation.HolderKey && origin.WorkflowVersion < confirmation.WorkflowVersion &&
                origin.GovernanceVersion < confirmation.GovernanceVersion && SameTickets(origin.Tickets, confirmation.Tickets),
                "Confirmation conflicts with reservation provenance.");
        }
    }

    private static Guid ValidateTicketCoordinates(TicketDocument ticket, Dictionary<string, PoolDocument> pools)
    {
        _ = Identity(ticket.InstanceId, "D");
        Require(!string.IsNullOrWhiteSpace(ticket.HolderKey) && ticket.Units > 0 &&
            pools.TryGetValue(ticket.PoolName, out var pool) && ticket.ProviderGeneration > 0 &&
            ticket.ProviderGeneration <= pool.NextProviderGeneration, "Invalid governance ticket.");
        return Identity(ticket.TicketId, "N");
    }

    private static Dictionary<string, int> Requirements(RequirementDocument[] requested, Dictionary<string, PoolDocument> pools)
    {
        var requirements = requested.ToDictionary(r => r.PoolName, r => r.Units, StringComparer.Ordinal);
        Require(requirements.Count > 0 && requirements.All(pair => pair.Value > 0 && pools.ContainsKey(pair.Key)),
            "Invalid governance requirements.");
        return requirements;
    }

    private static void ValidateProof(LeaseProofDocument proof, Dictionary<string, PoolDocument> pools, long version)
    {
        _ = Identity(proof.InstanceId, "D");
        Require(proof.Store != Guid.Empty && proof.Generation >= 0 && !string.IsNullOrWhiteSpace(proof.ObligationId) &&
            !string.IsNullOrWhiteSpace(proof.HolderKey) && !string.IsNullOrWhiteSpace(proof.FiberOccurrence) &&
            !string.IsNullOrWhiteSpace(proof.ScopeOccurrence) && LeaseProtectionToken.TryParse(proof.ProtectionToken, out _) &&
            proof.WorkflowVersion > 0 && proof.GovernanceVersion > 0 && proof.GovernanceVersion <= version,
            "Invalid governance lease provenance.");
        var requirements = Requirements(proof.Requirements, pools);
        var identities = new HashSet<Guid>();
        foreach (var ticket in proof.Tickets)
            Require(identities.Add(ValidateTicketCoordinates(ticket, pools)) &&
                requirements.Remove(ticket.PoolName, out var units) && units == ticket.Units &&
                ticket.ProtectionToken == proof.ProtectionToken && ticket.InstanceId == proof.InstanceId &&
                ticket.HolderKey == proof.HolderKey && ticket.FiberOccurrence == proof.FiberOccurrence &&
                (ticket.ScopeOccurrence ?? "root") == proof.ScopeOccurrence, "Lease proof disagrees with its ticket.");
        Require(requirements.Count == 0, "Incomplete lease proof.");
    }

    internal static bool SameTickets(TicketDocument[] left, TicketDocument[] right)
    {
        if (left.Length == 0 || left.Length != right.Length) return false;
        var tickets = left.ToDictionary(ticket => ticket.TicketId, StringComparer.Ordinal);
        // Review marking is mutable. The immutable coordinates survive every ownership phase.
        return right.All(ticket => tickets.Remove(ticket.TicketId, out var original) &&
            original == ticket with { ReviewMarked = original.ReviewMarked });
    }
}
