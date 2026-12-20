using System.Collections.Concurrent;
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
internal sealed class DurableContinuationPump(
    IWorkflowOutboxStore outboxStore,
    DurableWorkflowRuntime runtime,
    DurableCommandProcessor processor,
    TimeProvider? timeProvider = null,
    int maxDriveAttemptsBeforePark = DurableContinuationPump.DefaultMaxDriveAttemptsBeforePark,
    int maxDegreeOfParallelism = DurableContinuationPump.DefaultMaxDegreeOfParallelism,
    TimeSpan? initialFailureBackoff = null,
    IDurableDriverObserver? observer = null,
    IWorkflowInboxStore? inboxStore = null)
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
    private readonly SemaphoreSlim workers = new(maxDegreeOfParallelism, maxDegreeOfParallelism);
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;
    private readonly DurableAggregateLoader aggregateLoader = new(processor.EventStore);
    private readonly IDurableDriverObserver observer = observer ?? NullDurableDriverObserver.Instance;
    private readonly TimeSpan initialFailureBackoff = ValidateFailureBackoff(
        initialFailureBackoff ?? DefaultInitialFailureBackoff);

    /// <summary>
    /// Claims and processes one batch of continuation records. The claim is always restricted
    /// to the <c>continue</c> kind (DR-037), regardless of the selector on the request.
    /// </summary>
    public async Task<int> PumpOnceAsync(OutboxClaimRequest request, CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.MaxCount);
        if (request.LeaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(OutboxClaimRequest.LeaseDuration),
                request.LeaseDuration,
                "Lease duration must be positive.");
        }

        if (admissionToken.IsCancellationRequested) return 0;
        var grant = runtime.Capabilities;
        using var settlement = new WorkerSettlement(grant);
        var records = await outboxStore
            .ClaimAsync(
                request with
                {
                    KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
                    Capabilities = grant
                },
                cancellationToken)
            .ConfigureAwait(false);
        if (records.Count == 0)
        {
            return 0;
        }

        var failures = new ConcurrentQueue<Exception>();
        int processed;
        try
        {
            processed = await AdvanceBatchAsync(records, failures, cancellationToken, admissionToken).ConfigureAwait(false);
        }
        catch
        {
            // Parallel.ForEachAsync has joined all admitted groups. Only outstanding
            // attempts can now be released, including groups never given a worker.
            await Outbox.OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, records).ConfigureAwait(false);
            throw;
        }
        // Preserve the provider exception and stack for a single failed claim.
        if (failures is { Count: 1 }) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures.Single());
        if (!failures.IsEmpty) throw new AggregateException("Unable to process all continuations.", failures);
        return processed;
    }

    internal Task DrainPhysicalAsync(CancellationToken token) => processor.Runtime.DrainPhysicalAsync(token);

    // Independent of the continuation outbox. Losing a notification or a worker after
    // taking the epoch must not require a fresh user request to discover that stream.
    internal async Task RecoverExpiredAsync(int limit, TimeSpan interval, Action<Exception> report,
        CancellationToken stop, CancellationToken drain)
    {
        if (processor.Runtime.Authority is not { } authority) return;
        ValueTask<IReadOnlyList<Guid>> DiscoverAsync(int count, Guid? after)
        {
            if (runtime.Capabilities is not { } capabilities)
                return authority.DiscoverExpiredAsync(count, stop, after);
            // The provider keeps control, deadline and cleanup work visible independently
            // of the installed executors. Ordinary expired owners require exact support.
            var selection = authority as IWorkerRecoverySelection ?? processor.EventStore as IWorkerRecoverySelection
                ?? throw new InvalidOperationException("The provider does not support eligible owner recovery.");
            return selection.DiscoverEligibleAsync(capabilities, count, stop, after);
        }

        var active = new Dictionary<Guid, Task>();
        Guid? cursor = null;
        using var timer = new PeriodicTimer(interval, timeProvider);
        try
        {
            // The ordinary pump already runs at startup. Give it first access to
            // fresh claims instead of racing it for every runnable workflow.
            // Expired owners remain discoverable even if that pump is blocked.
            while (await timer.WaitForNextTickAsync(stop).ConfigureAwait(false))
            {
                foreach (var id in active.Where(entry => entry.Value.IsCompleted).Select(entry => entry.Key).ToArray())
                    active.Remove(id);
                if (active.Count >= maxDegreeOfParallelism) continue;
                try
                {
                    // Advance over incompatible partitions and repeated failures as well
                    // as successful drives. Never let the same failed prefix starve peers.
                    var candidates = await DiscoverAsync(limit + active.Count, cursor).ConfigureAwait(false);
                    if (candidates.Count == 0 && cursor.HasValue)
                    {
                        cursor = null;
                        candidates = await DiscoverAsync(limit + active.Count, null).ConfigureAwait(false);
                    }
                    foreach (var id in candidates)
                    {
                        if (stop.IsCancellationRequested || active.Count >= maxDegreeOfParallelism) break;
                        cursor = id;
                        if (!active.ContainsKey(id))
                            active.Add(id, Task.Run(() => RecoverOneAsync(id), CancellationToken.None));
                    }
                }
                catch (Exception error) when (!stop.IsCancellationRequested) { report(error); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(active.Values).ConfigureAwait(false); }

        async Task RecoverOneAsync(Guid id)
        {
            try
            {
                await workers.WaitAsync(stop).ConfigureAwait(false);
                try
                {
                    if (!stop.IsCancellationRequested)
                        await runtime.DriveAsync(InstanceId.Parse(id.ToString()), DurableDriveMode.RequiredShared,
                            drain).ConfigureAwait(false);
                }
                finally { workers.Release(); }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested || drain.IsCancellationRequested) { }
            catch (Exception error) { report(error); }
        }
    }

    private async Task<int> AdvanceBatchAsync(
        IReadOnlyList<OutboxWrite> records,
        ConcurrentQueue<Exception> failures,
        CancellationToken cancellationToken,
        CancellationToken admissionToken)
    {
        using var admission = CancellationTokenSource.CreateLinkedTokenSource(admissionToken, cancellationToken);
        var recordsByInstance = new Dictionary<InstanceId, List<OutboxWrite>>();
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            InstanceId? instance;
            try { instance = await PrepareAsync(record).ConfigureAwait(false); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                await ReleaseFailedAsync([record], error).ConfigureAwait(false);
                continue;
            }
            if (instance is null) continue;

            if (!recordsByInstance.TryGetValue(instance, out var claims))
            {
                recordsByInstance[instance] = claims = [];
            }

            claims.Add(record);
        }

        var mode = recordsByInstance.Count > 1 ? DurableDriveMode.RequiredShared : DurableDriveMode.Required;
        var processed = 0;
        await Parallel.ForEachAsync(
            recordsByInstance,
            new ParallelOptions
            {
                MaxDegreeOfParallelism = maxDegreeOfParallelism,
                CancellationToken = cancellationToken
            },
            async (group, _) =>
            {
                try
                {
                    // A delivery lease may have been acquired before shutdown
                    // while every worker was still occupied by recovery. Only
                    // groups already admitted to execution get the drain token.
                    try { await workers.WaitAsync(admission.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (admissionToken.IsCancellationRequested)
                    {
                        await Outbox.OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, group.Value).ConfigureAwait(false);
                        return;
                    }
                    try
                    {
                        if (admissionToken.IsCancellationRequested)
                        {
                            await Outbox.OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, group.Value).ConfigureAwait(false);
                            return;
                        }
                        var advanced = await AdvanceAsync(group.Key, group.Value, mode, cancellationToken).ConfigureAwait(false);
                        Interlocked.Add(ref processed, advanced);
                    }
                    finally { workers.Release(); }
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested)
                {
                    await ReleaseFailedAsync(group.Value, error).ConfigureAwait(false);
                }
            })
            .ConfigureAwait(false);
        return processed;

        async Task ReleaseFailedAsync(IReadOnlyList<OutboxWrite> claims, Exception error)
        {
            failures.Enqueue(error);
            try { await Outbox.OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, claims).ConfigureAwait(false); }
            catch (Exception cleanup) { failures.Enqueue(cleanup); }
        }

        async Task<InstanceId?> PrepareAsync(OutboxWrite record)
        {
            if (!string.Equals(record.Kind, OutboxKinds.Continue, StringComparison.Ordinal))
            {
                await outboxStore.ReleaseAsync(record.OutboxRecordId, record.DispatchAttempt, cancellationToken).ConfigureAwait(false);
                return null;
            }
            DurableContinuationSignal signal;
            try
            {
                signal = DurableContinuationSignal.Deserialize(record.Payload);
                if (signal.InstanceId is null || (record.WorkerInstanceId is { } expected && signal.InstanceId.Value != expected))
                    throw new JsonException("The continuation target differs from its lease.");
            }
            catch (JsonException)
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
    }

    private async Task<int> AdvanceAsync(
        InstanceId instanceId,
        IReadOnlyList<OutboxWrite> claims,
        DurableDriveMode mode,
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
                .DriveAsync(instanceId, mode, failureCursor, cancellationToken)
                .ConfigureAwait(false);

            // An admission can be the final command of a segment. A different host
            // cannot distinguish that live witness from a lost worker. Before settling
            // our claims, allow one fresh, single-command segment on the admitting
            // host. Never extend the exhausted segment or infer that work stopped.
            if (result.ImmediateDispatchPending)
            {
                result = await runtime
                    .DriveAsync(instanceId, DurableDriveMode.ImmediateDispatch, failureCursor, cancellationToken)
                    .ConfigureAwait(false);
            }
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
            var inboxPoisoned = await TryMarkVersionBindingInboxPoisonAsync(
                    instanceId,
                    claims,
                    cancellationToken)
                .ConfigureAwait(false);
            if (inboxPoisoned is null)
            {
                return 0;
            }

            if (inboxPoisoned.Value)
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

    private async Task<bool?> TryMarkVersionBindingInboxPoisonAsync(
        InstanceId instanceId,
        IReadOnlyList<OutboxWrite> claims,
        CancellationToken cancellationToken)
    {
        try
        {
            return await MarkVersionBindingInboxPoisonAsync(instanceId, cancellationToken).ConfigureAwait(false);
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

    private async Task<bool> MarkVersionBindingInboxPoisonAsync(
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

        foreach (var eventId in aggregate.Snapshot.PendingResumes
                     .Select(resume => resume.MatchedEventId)
                     .Distinct())
        {
            await inboxStore.MarkPoisonedAsync(
                new InboxRecordIdentity(eventId, instanceId),
                InboxRecordState.Applied,
                DurableInboxPoisonCodes.DefinitionBindingUnavailable,
                aggregate.ErrorSummary,
                cancellationToken).ConfigureAwait(false);
        }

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
