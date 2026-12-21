using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Execution;

internal sealed class DurableStartService(DurableCommandProcessor commandProcessor)
{
    // Serialize only equal start keys. An unrelated start must not wait for a
    // blocked provider append. The durable binding still arbitrates other hosts.
    private readonly Lock gate = new();
    private readonly Dictionary<string, Admission> admissions = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StartedWorkflowIdempotencyRecord>
        startedInstances = new(StringComparer.Ordinal);

    private sealed class Admission
    {
        internal SemaphoreSlim Permit { get; } = new(1, 1);
        internal int Users;
    }

    internal async Task<StartOrGetResult> StartOrGetAsync(
        StartOrGetRequest request,
        CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var binding = commandProcessor.Definitions?.ResolveBinding(request.DefinitionId, request.DefinitionVersion);
        request = request with { ContractDigest = binding?.ContractDigest };
        Admission entry;
        lock (gate)
        {
            if (!admissions.TryGetValue(request.IdempotencyKey, out entry!))
                admissions.Add(request.IdempotencyKey, entry = new Admission());
            entry.Users++;
        }
        var admitted = false;
        try
        {
            // Before ProcessAsync there is no start commit to drain. In particular,
            // waiting behind a same-key start must not reserve the shutdown window.
            var readToken = admissionToken.CanBeCanceled ? admissionToken : cancellationToken;
            await entry.Permit.WaitAsync(readToken).ConfigureAwait(false);
            admitted = true;
            if (startedInstances.TryGetValue(request.IdempotencyKey, out var existing))
            {
                return Matches(existing, request)
                    ? StartOrGetResult.Existing(existing.InstanceId)
                    : StartOrGetResult.StartedConflict(existing);
            }

            var durableExisting = await TryGetDurableExistingAsync(request, readToken).ConfigureAwait(false);
            if (durableExisting is not null)
            {
                return durableExisting;
            }

            admissionToken.ThrowIfCancellationRequested();
            var instanceId = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var result = await commandProcessor
                .ProcessAsync(
                    new StartWorkflowCommand
                    {
                        CommandId = CommandId.New(),
                        InstanceId = instanceId,
                        RequestedAt = request.RequestedAt,
                        DefinitionId = request.DefinitionId,
                        DefinitionVersion = request.DefinitionVersion,
                        IdempotencyKey = request.IdempotencyKey,
                        DefinitionFingerprint = request.DefinitionFingerprint,
                        InputFingerprint = request.InputFingerprint,
                        InputSchemaDigest = request.Input?.SchemaDigest,
                        ContractDigest = request.ContractDigest,
                        ProtectedPolicyDigest = binding?.ProtectedPolicyDigest,
                        InputContentType = request.Input?.ContentType,
                        InputPayload = request.Input?.Payload
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (result.Outcome != DurableCommandOutcome.Committed)
            {
                var winner = await TryGetDurableExistingAsync(request, cancellationToken).ConfigureAwait(false);
                if (winner is not null)
                {
                    return winner;
                }

                var pendingConflict = await TryGetPendingConflictAsync(request, cancellationToken).ConfigureAwait(false);
                if (pendingConflict is not null)
                {
                    return StartOrGetResult.PendingConflict(pendingConflict);
                }

                throw new InvalidOperationException(
                    $"StartOrGet could not start workflow for key '{request.IdempotencyKey}': {result.Message}");
            }

            startedInstances[request.IdempotencyKey] = ToRecord(request, instanceId);
            return StartOrGetResult.NewlyCreated(instanceId);
        }
        finally
        {
            if (admitted) entry.Permit.Release();
            lock (gate)
            {
                if (--entry.Users == 0)
                {
                    admissions.Remove(request.IdempotencyKey);
                    entry.Permit.Dispose();
                }
            }
        }
    }

    private async Task<StartOrGetResult?> TryGetDurableExistingAsync(
        StartOrGetRequest request,
        CancellationToken cancellationToken)
    {
        var durableExisting = await commandProcessor
            .GetStartedAsync(request.IdempotencyKey, cancellationToken)
            .ConfigureAwait(false);
        if (!durableExisting.HasValue)
        {
            return null;
        }

        startedInstances[request.IdempotencyKey] = durableExisting.Value;
        return Matches(durableExisting.Value, request)
            ? StartOrGetResult.Existing(durableExisting.Value.InstanceId)
            : StartOrGetResult.StartedConflict(durableExisting.Value);
    }

    private async Task<InboxStartIntentRecord?> TryGetPendingConflictAsync(
        StartOrGetRequest request,
        CancellationToken cancellationToken)
    {
        Option<InboxStartIntentRecord> pending;
        try
        {
            pending = await commandProcessor
                .GetStartIntentAsync(request.IdempotencyKey, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return null;
        }

        if (!pending.HasValue)
        {
            return null;
        }

        var intent = pending.Value;
        return intent.State == InboxStartIntentState.Poisoned ||
               !intent.DefinitionId.Equals(request.DefinitionId) ||
               !intent.DefinitionVersion.Equals(request.DefinitionVersion) ||
               intent.WorkflowInputSchemaDigest != request.Input?.SchemaDigest ||
               !string.Equals(
                   intent.WorkflowInputFingerprint,
                   request.InputFingerprint,
                   StringComparison.Ordinal)
            ? intent
            : null;
    }

    private static bool Matches(StartedWorkflowIdempotencyRecord existing, StartOrGetRequest request)
    {
        return existing.DefinitionId.Equals(request.DefinitionId) &&
               existing.DefinitionVersion.Equals(request.DefinitionVersion) &&
               string.Equals(
                   existing.DefinitionFingerprint,
                   request.DefinitionFingerprint,
                   StringComparison.Ordinal) &&
               existing.InputSchemaDigest == request.Input?.SchemaDigest &&
               existing.ContractDigest == request.ContractDigest &&
               string.Equals(existing.InputFingerprint, request.InputFingerprint, StringComparison.Ordinal);
    }

    private static StartedWorkflowIdempotencyRecord ToRecord(
        StartOrGetRequest request,
        InstanceId instanceId)
    {
        return new StartedWorkflowIdempotencyRecord(
            request.IdempotencyKey,
            instanceId,
            request.DefinitionId,
            request.DefinitionVersion,
            request.DefinitionFingerprint,
            request.InputFingerprint)
        {
            InputSchemaDigest = request.Input?.SchemaDigest,
            ContractDigest = request.ContractDigest
        };
    }
}

internal sealed record StartOrGetRequest(
    string IdempotencyKey,
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    string DefinitionFingerprint,
    string InputFingerprint,
    SerializedPayload? Input,
    DateTimeOffset RequestedAt)
{
    internal string? ContractDigest { get; init; }
}

internal sealed record StartOrGetResult(
    InstanceId? InstanceId,
    bool Created,
    StartedWorkflowIdempotencyRecord? ConflictingBinding,
    InboxStartIntentRecord? ConflictingPendingIntent)
{
    internal static StartOrGetResult NewlyCreated(InstanceId instanceId) =>
        new(instanceId, true, null, null);

    internal static StartOrGetResult Existing(InstanceId instanceId) =>
        new(instanceId, false, null, null);

    internal static StartOrGetResult StartedConflict(StartedWorkflowIdempotencyRecord conflict) =>
        new(conflict.InstanceId, false, conflict, null);

    internal static StartOrGetResult PendingConflict(InboxStartIntentRecord conflict) =>
        new(null, false, null, conflict);
}
