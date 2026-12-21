using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Internal;

namespace OrcaCore.Engine.Durable.Driver;

using WorkflowStatus = global::OrcaCore.WorkflowInstanceStatus;

/// <summary>
/// Claims internal <c>continue</c> outbox records and drives the referenced instances to their
/// next suspension point (DR-034). The pump is the restart-safety net behind the in-process
/// happy path: the committing host usually continues immediately, so most claims resolve as
/// no-ops — the driver reloads the committed position, finds no work, and the record is marked
/// processed. Repeated drive failures follow the poison path: bounded retries paced by the
/// pump interval, then the instance parks with a diagnostic (DR-036).
/// </summary>
internal sealed partial class DurableContinuationPump(
    IWorkflowOutboxStore outboxStore,
    DurableWorkflowRuntime runtime,
    DurableCommandProcessor processor,
    TimeProvider? timeProvider = null,
    int maxDriveAttemptsBeforePark = DurableContinuationPump.DefaultMaxDriveAttemptsBeforePark,
    int maxDegreeOfParallelism = DurableContinuationPump.DefaultMaxDegreeOfParallelism,
    TimeSpan? initialFailureBackoff = null,
    IDurableDriverObserver? observer = null,
    IWorkflowInboxStore? inboxStore = null,
    ContinuationGroupingOptions? grouping = null)
{
    /// <summary>
    /// Default bounded drive attempts before a failing instance parks as poison (DR-036).
    /// </summary>
    public const int DefaultMaxDriveAttemptsBeforePark = 5;

    /// <summary>
    /// Default bounded worker concurrency for one pump cycle (DR-033). Instances advance in
    /// parallel; commands for one instance stay lane-serialized inside the processor.
    /// </summary>
    public const int DefaultMaxDegreeOfParallelism = 8;

    /// <summary>
    /// Default durable backoff after the first failed advancement attempt.
    /// </summary>
    public static TimeSpan DefaultInitialFailureBackoff { get; } = TimeSpan.FromSeconds(1);

    private static TimeSpan MaximumFailureBackoff { get; } = TimeSpan.FromMinutes(1);

    // Discovery and outbox claims are independent sources of work, but the
    // configured continuation concurrency is a single worker budget per pump.
    private readonly Capacity workers = new(maxDegreeOfParallelism);
    private readonly Capacity extras = new((grouping ?? ContinuationGroupingOptions.Default).ContinuationExtraRecordLimit);
    private readonly ContinuationGroupingOptions limits = ResolveLimits(grouping, maxDegreeOfParallelism);

    private static ContinuationGroupingOptions ResolveLimits(ContinuationGroupingOptions? options, int concurrency)
    {
        var resolved = options ?? ContinuationGroupingOptions.Default with { ContinuationWorkerConcurrency = concurrency };
        resolved.Validate();
        if (resolved.ContinuationWorkerConcurrency != concurrency)
            throw new ArgumentException("The pump and the continuation profile must agree on worker capacity.", nameof(options));
        return resolved;
    }

    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly DurableAggregateLoader aggregateLoader = new(processor.EventStore);
    private readonly IDurableDriverObserver observer = observer ?? NullDurableDriverObserver.Instance;
    private readonly TimeSpan initialFailureBackoff = ValidateFailureBackoff(
        initialFailureBackoff ?? DefaultInitialFailureBackoff);

    internal void RetainCleanup(Task cleanup) => processor.Runtime.RetainPhysical(cleanup);

    internal Task DrainPhysicalAsync(CancellationToken token) => processor.Runtime.DrainPhysicalAsync(token);

    private async Task<InstanceId?> PrepareAsync(OutboxWrite record, CancellationToken cancellationToken)
    {
        if (!string.Equals(record.Kind, OutboxKinds.Continue, StringComparison.Ordinal))
        {
            await outboxStore.ReleaseAsync(record.OutboxRecordId, record.DispatchAttempt, cancellationToken).ConfigureAwait(false);
            return null;
        }
        DurableContinuationSignal signal;
        try
        {
            if (record.Payload is null) throw new JsonException("Missing continuation payload.");
            signal = DurableContinuationSignal.Deserialize(record.Payload);
            if (signal.InstanceId is null || signal.InstanceId.Value == Guid.Empty ||
                ((record.ClaimedStreamId ?? record.WorkerInstanceId) is { } expected && signal.InstanceId.Value != expected))
                throw new JsonException("The continuation target differs from its lease.");
        }
        // The instance converter uses InstanceId.Parse. Guid text and the
        // all-zero identity fail before the strongly typed signal is returned.
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
        {
            // An unreadable signal can never advance anything; retrying it would loop.
            await outboxStore
                .MarkAsync(record.OutboxRecordId, record.DispatchAttempt, OutboxRecordState.Poisoned, cancellationToken)
                .ConfigureAwait(false);
            return null;
        }

        if (signal.NotBefore is { } notBefore && notBefore > timeProvider.GetUtcNow())
        {
            await outboxStore.ReleaseAsync(record.OutboxRecordId, record.DispatchAttempt, cancellationToken).ConfigureAwait(false);
            return null;
        }

        await ObserveContinuationStartedAsync(signal, cancellationToken).ConfigureAwait(false);
        return signal.InstanceId;
    }

    private async Task<int> AdvanceAsync(
        InstanceId instanceId,
        IReadOnlyList<OutboxWrite> claims,
        DurableDriveMode mode,
        CancellationToken admissionToken,
        CancellationToken cancellationToken)
    {
        DurableSegmentResult result;
        var failureCursor = new DurableDriveFailureCursor();
        try
        {
            var before = await aggregateLoader.LoadAsync(instanceId, cancellationToken).ConfigureAwait(false);
            if (before.ContinuationRetryNotBefore is { } notBefore && notBefore > timeProvider.GetUtcNow())
            {
                await ReleaseAllAsync(claims, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            result = await runtime
                .DriveVisitAsync(instanceId, mode, failureCursor, admissionToken, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkAllAsync(claims, OutboxRecordState.Retryable, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception exception)
        {
            return await HandleDriveFailureAsync(instanceId, claims, exception, failureCursor).ConfigureAwait(false);
        }

        if (result.Outcome == DurableSegmentOutcome.Conflict)
        {
            // Another mutator kept moving the stream past the driver's bounded retries; the
            // signal stays claimable and a later cycle re-reads the committed position.
            await MarkAllAsync(claims, OutboxRecordState.Retryable, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        if (result.Outcome == DurableSegmentOutcome.BudgetExhausted && !result.CommittedProgress)
        {
            // No progress commit means no successor continuation exists. Consuming this claim
            // would strand the runnable instance; keep the existing signal retryable instead.
            await MarkAllAsync(claims, OutboxRecordState.Retryable, cancellationToken)
                .ConfigureAwait(false);
            return 0;
        }

        if (result.Outcome == DurableSegmentOutcome.Parked)
        {
            var versionPark = await TryReadVersionBindingParkAsync(
                    instanceId,
                    claims,
                    cancellationToken)
                .ConfigureAwait(false);
            if (versionPark is null)
            {
                return 0;
            }

            if (versionPark.Value)
            {
                await MarkAllAsync(claims, OutboxRecordState.Poisoned, cancellationToken)
                    .ConfigureAwait(false);
                return 0;
            }
        }

        if (!await ResetFailureStateAsync(instanceId, failureCursor, cancellationToken).ConfigureAwait(false))
        {
            await MarkAllAsync(claims, OutboxRecordState.Retryable, cancellationToken).ConfigureAwait(false);
            return 0;
        }

        return await MarkAllAsync(claims, OutboxRecordState.Dispatched, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool?> TryReadVersionBindingParkAsync(
        InstanceId instanceId,
        IReadOnlyList<OutboxWrite> claims,
        CancellationToken cancellationToken)
    {
        try
        {
            return await IsVersionBindingParkAsync(instanceId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await MarkAllAsync(claims, OutboxRecordState.Retryable, CancellationToken.None)
                .ConfigureAwait(false);
            throw;
        }
        catch (Exception)
        {
            await RetryUnattributedFailureAsync(claims).ConfigureAwait(false);
            return null;
        }
    }

    private async Task<bool> IsVersionBindingParkAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        if (inboxStore is null)
        {
            return false;
        }

        var aggregate = await aggregateLoader.LoadAsync(instanceId, cancellationToken).ConfigureAwait(false);
        if (aggregate.ParkReason != DurableParkReason.VersionBinding)
        {
            return false;
        }

        // The wait match consumed the original delivery. Drift parks the workflow and
        // poisons only its continuation. It never makes the already applied event replayable.
        return true;
    }

    private async Task<int> HandleDriveFailureAsync(
        InstanceId instanceId,
        IReadOnlyList<OutboxWrite> claims,
        Exception exception,
        DurableDriveFailureCursor failureCursor)
    {
        DurableLoadedExecutionState? failureState = null;
        try
        {
            // The recovery read classifies origin; it never grants a failed worker new authority.
            if (failureCursor.ObservedThrough is { } observedThrough)
            {
                var loaded = await aggregateLoader.LoadExecutionStateAsync(instanceId, CancellationToken.None).ConfigureAwait(false);
                var current = loaded.Aggregate;
                var checkpointVersion = loaded.Checkpoint.HasValue ? (StreamVersion?)loaded.Checkpoint.Value.StreamVersion : null;
                var sameGeneration = !loaded.NeedsPositionReload && !current.IsTerminal && current.Status is not null &&
                    current.ParkReason is null && current.StreamVersion.Value >= observedThrough.Value &&
                    (checkpointVersion is null || checkpointVersion.Value.Value <= observedThrough.Value);
                if (sameGeneration && current.StreamVersion != observedThrough)
                {
                    var suffix = await processor.EventStore.LoadTailAsync(new WorkflowStreamId(instanceId),
                        observedThrough, CancellationToken.None).ConfigureAwait(false);
                    sameGeneration = suffix.Count == current.StreamVersion.Value - observedThrough.Value &&
                        suffix.All(fact => fact is WorkflowContinuationAttemptResetEvent ||
                            fact is WorkflowContinuationAttemptFailedEvent failed && failed.PositionStreamVersion == checkpointVersion);
                }
                if (sameGeneration) failureState = loaded;
            }
        }
        catch
        {
            // Unknown origin/read failure retains the original claim; disposition is outside this catch.
        }
        if (failureState is null)
            return await RetryUnattributedFailureAsync(claims).ConfigureAwait(false);
        var aggregate = failureState.Aggregate;
        var checkpoint = failureState.Checkpoint;
        var positionStreamVersion = checkpoint.HasValue
            ? (StreamVersion?)checkpoint.Value.StreamVersion
            : null;
        var samePosition = aggregate.ContinuationFailurePositionStreamVersion == positionStreamVersion;
        var attempts = samePosition ? aggregate.ContinuationFailureCount + 1 : 1;
        var errorSummary = $"{exception.GetType().Name}: {exception.Message}";
        if (attempts < maxDriveAttemptsBeforePark)
        {
            var failure = await processor
                .ProcessAsync(
                    new DurableContinuationAttemptFailedCommand(
                        CommandId.New(),
                        instanceId,
                        timeProvider.GetUtcNow(),
                        errorSummary,
                        positionStreamVersion,
                        timeProvider.GetUtcNow().Add(FailureBackoff(attempts)),
                        aggregate.StreamVersion),
                    CancellationToken.None)
                .ConfigureAwait(false);
            // Keep the claimed signal retryable even when the failure fact committed. A
            // Waiting instance with a runnable sibling has no runnable checkpoint on this
            // failure decision, so continuation materialization may emit no successor. The
            // persisted ContinuationRetryNotBefore throttles this retained signal; when a
            // successor was also emitted, the next pump groups both by instance and drives once.
            await MarkAllAsync(claims, OutboxRecordState.Retryable, CancellationToken.None)
                .ConfigureAwait(false);
            return 0;
        }

        var parked = await processor
            .ProcessAsync(
                new DurableParkCommand(
                    CommandId.New(),
                    instanceId,
                    timeProvider.GetUtcNow(),
                    DurableParkReason.Poison,
                    $"Continuation advancement failed {attempts} times; last: " +
                    errorSummary,
                    attempts,
                    positionStreamVersion)
                {
                    ExpectedStreamVersion = aggregate.StreamVersion
                },
                CancellationToken.None)
            .ConfigureAwait(false);
        var parkedDisposition = parked.Outcome == DurableCommandOutcome.Conflict
            ? OutboxRecordState.Retryable
            : OutboxRecordState.Poisoned;
        await MarkAllAsync(claims, parkedDisposition, CancellationToken.None)
            .ConfigureAwait(false);
        return 0;
    }

    private async Task<int> RetryUnattributedFailureAsync(IReadOnlyList<OutboxWrite> claims)
    {
        await MarkAllAsync(claims, OutboxRecordState.Retryable, CancellationToken.None).ConfigureAwait(false);
        return 0;
    }

    private async Task<bool> ResetFailureStateAsync(
        InstanceId instanceId,
        DurableDriveFailureCursor failureCursor,
        CancellationToken cancellationToken)
    {
        try
        {
            var loaded = await aggregateLoader.LoadExecutionStateAsync(instanceId, cancellationToken).ConfigureAwait(false);
            var aggregate = loaded.Aggregate;
            if (aggregate.ContinuationFailureCount == 0 ||
                aggregate.IsTerminal ||
                aggregate.ParkReason is not null)
            {
                return true;
            }

            // A successful old drive may clear only the failures it actually observed.
            // New bookkeeping is additive authority for a failed drive, never reset authority.
            if (loaded.NeedsPositionReload || failureCursor.ObservedThrough != aggregate.StreamVersion)
                return false;

            var reset = await processor
                .ProcessAsync(
                    new DurableContinuationAttemptResetCommand(
                        CommandId.New(),
                        instanceId,
                        timeProvider.GetUtcNow(),
                        aggregate.StreamVersion),
                    cancellationToken)
                .ConfigureAwait(false);
            return reset.Outcome != DurableCommandOutcome.Conflict;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private TimeSpan FailureBackoff(int attempt)
    {
        var multiplier = Math.Pow(2, Math.Max(0, attempt - 1));
        var milliseconds = Math.Min(
            MaximumFailureBackoff.TotalMilliseconds,
            initialFailureBackoff.TotalMilliseconds * multiplier);
        return TimeSpan.FromMilliseconds(milliseconds);
    }

    private static TimeSpan ValidateFailureBackoff(TimeSpan value)
    {
        return value > TimeSpan.Zero
            ? value
            : throw new ArgumentOutOfRangeException(nameof(initialFailureBackoff), value, "Backoff must be positive.");
    }

    private async ValueTask ObserveContinuationStartedAsync(
        DurableContinuationSignal signal,
        CancellationToken cancellationToken)
    {
        var lag = timeProvider.GetUtcNow() - signal.OccurredAt;
        if (lag < TimeSpan.Zero)
        {
            lag = TimeSpan.Zero;
        }

        try
        {
            await observer
                .OnContinuationStartedAsync(
                    new DurableContinuationObservation(
                        ProviderName(outboxStore),
                        "claimed",
                        lag),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            // Driver observations are diagnostics and must not alter claim disposition.
        }
    }

    private static string ProviderName(object provider)
    {
        return provider.GetType().Name
            .Replace("WorkflowProvider", string.Empty, StringComparison.Ordinal)
            .Replace("WorkflowStore", string.Empty, StringComparison.Ordinal)
            .Replace("EventStore", string.Empty, StringComparison.Ordinal);
    }

    private async Task ReleaseAllAsync(
        IReadOnlyList<OutboxWrite> claims,
        CancellationToken cancellationToken)
    {
        foreach (var claim in claims)
        {
            await outboxStore.ReleaseAsync(claim.OutboxRecordId, claim.DispatchAttempt, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<int> MarkAllAsync(
        IReadOnlyList<OutboxWrite> claims,
        OutboxRecordState state,
        CancellationToken cancellationToken)
    {
        var applied = 0;
        foreach (var claim in claims)
        {
            if (await outboxStore.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, state, cancellationToken).ConfigureAwait(false))
            {
                applied++;
            }
        }
        return applied;
    }
}
