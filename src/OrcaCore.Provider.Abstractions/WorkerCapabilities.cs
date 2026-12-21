using System.Security.Cryptography;
using OrcaCore.Abstractions.Durable;

namespace OrcaCore.Abstractions.Providers;

// Frozen per host and catalog revision. Providers consume only opaque coordinates,
// never a CLR type name, a deserialized payload or a mutable worker directory.
internal sealed record WorkerCapabilities(
    Guid Incarnation, IReadOnlySet<string> Definitions, IReadOnlySet<string> Executions,
    IReadOnlySet<string> Readers, IReadOnlySet<string> Writers)
{
    internal string? Partition { get; init; }
    internal string? Destination { get; init; }
    // The exact plan is registered, but a missing protected integration precludes business claims.
    internal IReadOnlySet<string>? SettlementOnlyExecutions { get; init; }

    internal bool CanSettle(WorkerActivation activation) =>
        SettlementOnlyExecutions?.Contains(activation.Execution) == true;

    internal bool CanExecute(WorkerActivation activation) =>
        Executions.Contains(activation.Execution) && activation.Readers.All(Readers.Contains);

    internal bool CanRecover(InstanceAuthority row, WorkerActivation? activation, DateTimeOffset now) =>
        (Partition is null || row.Partition is null || row.Partition == Partition) &&
        (activation is null || row.Control != InstanceControl.None || row.CleanupPending || row.PendingConfirmations.Count != 0 ||
         CanSettle(activation) && row.Settlements.Values.Any(duty => duty.Due <= now) ||
         row.Activity.Values.Any(a => !a.Residual && a.Returned is null) || row.WorkflowDeadline <= now || CanExecute(activation));

    internal static string DefinitionKey(Guid id, int version) => FormattableString.Invariant($"{id:N}/{version}");

    internal static string ExecutionKey(Guid id, int version, string plan, string digest, string? policy = null) =>
        DefinitionKey(id, version) + "/" + plan + "/" + digest + (policy is null ? "" : "/" + policy);

    internal static string ReaderKey(string name, int version, string digest, string nominal) =>
        WriterKey(name, version, digest) + "/" + nominal;

    internal static string WriterKey(string name, int version, string digest) =>
        DefinitionKeyHash(name) + "/" + version.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + digest;

    private static string DefinitionKeyHash(string name)
    {
        var bytes = new byte[checked(name.Length * 2)];
        for (int i = 0; i < name.Length; ++i)
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), name[i]);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    internal void EnsureIncarnation(Guid actual)
    {
        if (actual == Guid.Empty || Incarnation != actual)
            throw new InvalidOperationException("Capabilities were issued for another workflow store incarnation.");
    }
}

internal sealed record WorkerActivation(string Definition, string Execution, string[] Readers)
{
    internal static WorkerActivation? From(DurableExecutionEnvelopeV2 envelope)
    {
        var binding = envelope.PlanBinding;
        if (binding.ContractDigest is not { } digest) return null;
        var id = binding.DefinitionId.Value;
        var version = binding.DefinitionVersion.Value;
        // Static typed readers are already pinned by the exact role-labelled
        // manifest. Dynamic waits additionally require their live nominal readers.
        var readers = envelope.OwnedObligations
            .Where(o => o.Kind is DurableOwnedObligationKind.Wait or DurableOwnedObligationKind.PendingResume &&
                        o.SelectedSignalOnly == false)
            .Select(o => o.SelectedEventName is { } name && o.SelectedEventVersion is { } eventVersion &&
                         o.PayloadSchemaDigest is { } wire && o.PayloadTypeBinding is { } nominal
                ? WorkerCapabilities.ReaderKey(name, eventVersion, wire, nominal)
                : throw new InvalidDataException("Missing dynamic reader identity."))
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(WorkerCapabilities.DefinitionKey(id, version),
            WorkerCapabilities.ExecutionKey(id, version, binding.PlanFingerprint, digest, binding.ProtectedPolicyDigest), readers);
    }

    internal static WorkerActivation? From(WorkflowStartedEvent start) =>
        start.ContractDigest is { } digest && start.DefinitionFingerprint is { } fingerprint
            ? new(WorkerCapabilities.DefinitionKey(start.DefinitionId.Value, start.DefinitionVersion.Value),
                WorkerCapabilities.ExecutionKey(start.DefinitionId.Value, start.DefinitionVersion.Value, fingerprint, digest, start.ProtectedPolicyDigest), [])
            : null;
}

internal interface IWorkerInboxSelection
{
    Task<IReadOnlyList<InboxRecord>> ListEligibleAsync(WorkerCapabilities capabilities,
        long after, int limit, DateTimeOffset? retryAt, CancellationToken token);
}

internal interface IWorkerRecoverySelection
{
    ValueTask<IReadOnlyList<Guid>> DiscoverEligibleAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token, Guid? after = null);
}

internal sealed record WorkerBacklog(string Lane, string Key, bool Eligible, long Pending, DateTimeOffset? Oldest);

internal interface IWorkerBacklog
{
    Task<IReadOnlyList<WorkerBacklog>> ReadBacklogAsync(WorkerCapabilities capabilities,
        int limit, CancellationToken token);
}

// Keep the claim's original incarnation through decorators and cancellation cleanup.
// The provider rechecks it under the same transaction as each settlement.
internal sealed class WorkerSettlement : IDisposable
{
    private static readonly AsyncLocal<WorkerCapabilities?> Granted = new();
    private readonly WorkerCapabilities? previous = Granted.Value;

    internal WorkerSettlement(WorkerCapabilities? grant) => Granted.Value = grant;
    internal static WorkerCapabilities? Current => Granted.Value;
    public void Dispose() => Granted.Value = previous;
}
