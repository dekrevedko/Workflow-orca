using System.Diagnostics;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Diagnostics;

namespace OrcaCore.Engine.Durable.Outbox;

/// <summary>
/// Claims committed durable outbox records and dispatches them through the configured dispatcher.
/// </summary>
internal sealed class DurableOutboxPump(
    IWorkflowOutboxStore outboxStore,
    IMessageDispatcher dispatcher,
    IOutboxPumpObserver? observer = null,
    TimeProvider? timeProvider = null,
    bool workflowEventLane = false)
{
    private static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMinutes(5);
    private readonly TimeProvider timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>
    /// Claims and dispatches at most <paramref name="maxCount"/> outbox records.
    /// </summary>
    public async Task<int> PumpOnceAsync(int maxCount, CancellationToken cancellationToken)
    {
        return await PumpOnceAsync(
            new OutboxClaimRequest(maxCount, timeProvider.GetUtcNow(), DefaultLeaseDuration),
            cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// DR-037: the legacy dispatcher pump excludes every runtime-owned or application-event lane.
    /// A caller-supplied selector is honored, but continuation records remain unconditionally
    /// internal and any provider record outside the selected lane is released rather than dispatched.
    /// </summary>
    private OutboxClaimRequest SelectDispatchLane(OutboxClaimRequest request)
    {
        if (workflowEventLane)
            return request with { KindSelector = request.KindSelector?.Matches(OutboxKinds.WorkflowEvent) == false
                ? OutboxKindSelector.Including() : OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) };
        string[] reserved = [OutboxKinds.Continue, OutboxKinds.WorkflowEvent,
            "dag-child-start-v1", "dag-child-join-v1", "dag-child-cancel-v1", "dag-run-ready-v1"];
        return request with { KindSelector = request.KindSelector?.Include is { } included
            ? OutboxKindSelector.Including(included.Except(reserved, StringComparer.Ordinal).ToArray())
            : OutboxKindSelector.Excluding((request.KindSelector?.Exclude ?? new HashSet<string>())
                .Concat(reserved).Distinct(StringComparer.Ordinal).ToArray()) };
    }

    /// <summary>
    /// Claims and dispatches outbox records using a recoverable lease.
    /// </summary>
    public async Task<int> PumpOnceAsync(
        OutboxClaimRequest request,
        CancellationToken cancellationToken)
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

        using var activity = OrcaCoreDurableDiagnostics.ActivitySource.StartActivity(
            OrcaCoreDiagnostics.OutboxPumpCycleActivity);
        activity?.SetTag(OrcaCoreDiagnostics.OutboxMaxCountKey, request.MaxCount);

        var dispatchRequest = SelectDispatchLane(request);
        var records = await outboxStore
            .ClaimAsync(dispatchRequest, cancellationToken)
            .ConfigureAwait(false);
        activity?.SetTag(OrcaCoreDiagnostics.OutboxClaimedCountKey, records.Count);

        var dispatched = 0;
        var dispatchAttempts = 0;
        var successes = 0;
        var retryableFailures = 0;
        var permanentFailures = 0;
        var index = 0;
        try
        {
            for (; index < records.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var record = records[index];
                if (string.Equals(record.Kind, OutboxKinds.Continue, StringComparison.Ordinal) ||
                    (!workflowEventLane && record.Kind == OutboxKinds.WorkflowEvent) ||
                    record.Kind is "dag-child-start-v1" or "dag-child-join-v1" or "dag-child-cancel-v1" or "dag-run-ready-v1" ||
                    dispatchRequest.KindSelector is { } selector && !selector.Matches(record.Kind))
                {
                    await outboxStore
                        .ReleaseAsync(record.OutboxRecordId, record.DispatchAttempt, cancellationToken)
                        .ConfigureAwait(false);
                    continue;
                }

                var dispatchStopwatch = Stopwatch.StartNew();
                using var dispatchActivity =
                    OrcaCoreDurableDiagnostics.ActivitySource.StartActivity(
                        OrcaCoreDiagnostics.OutboxDispatchActivity);
                dispatchActivity?.SetTag(OrcaCoreDiagnostics.OutboxKindKey, record.Kind);
                dispatchActivity?.SetTag(OrcaCoreDiagnostics.OutboxRecordIdKey, record.OutboxRecordId.ToString());
                try
                {
                    dispatchAttempts++;
                    var outcome = dispatcher is IDetailedOutboxMessageDispatcher detailedDispatcher
                        ? await detailedDispatcher
                            .DispatchDetailedAsync(record, cancellationToken)
                            .ConfigureAwait(false)
                        : new OutboxDispatchOutcome(
                            await dispatcher.DispatchAsync(record, cancellationToken).ConfigureAwait(false));
                    if (outcome.Result == DispatchResult.PermanentFailure && outcome.FailureCode is null && record.Kind == DurableLifecycleOutbox.Kind)
                        outcome = outcome with { FailureCode = DurableLifecycleOutbox.PermanentFailureCode, FailureDetail = outcome.FailureDetail ?? DurableLifecycleOutbox.PermanentFailureDetail };
                    var result = outcome.Result;
                    dispatchStopwatch.Stop();
                    dispatchActivity?.SetTag(OrcaCoreDiagnostics.OutboxResultKey, ToResultTag(result));
                    if (result is not DispatchResult.Success)
                    {
                        dispatchActivity?.SetStatus(ActivityStatusCode.Error, result.ToString());
                    }

                    switch (result)
                    {
                        case DispatchResult.Success:
                            successes++;
                            break;
                        case DispatchResult.RetryableFailure:
                            retryableFailures++;
                            break;
                        case DispatchResult.PermanentFailure:
                            permanentFailures++;
                            break;
                    }

                    await ObserveDispatchCompletedAsync(
                        record,
                        result,
                        dispatchStopwatch.Elapsed,
                        null,
                        cancellationToken)
                        .ConfigureAwait(false);
                    bool applied;
                    if (result == DispatchResult.PermanentFailure && outcome.FailureCode is { } failureCode)
                    {
                        applied = await outboxStore
                            .MarkPoisonedAsync(
                                record.OutboxRecordId,
                                record.DispatchAttempt,
                                failureCode,
                                outcome.FailureDetail,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        applied = await outboxStore
                            .MarkAsync(record.OutboxRecordId, record.DispatchAttempt, ToState(result), cancellationToken)
                            .ConfigureAwait(false);
                    }
                    if (applied) dispatched++;
                }
                // A transport can cancel just one send. Only the batch token
                // terminates delivery of the other independently leased records.
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    dispatchStopwatch.Stop();
                    retryableFailures++;
                    dispatchActivity?.SetTag(
                        OrcaCoreDiagnostics.OutboxResultKey,
                        OrcaCoreDiagnostics.RetryableDispatchResult);
                    dispatchActivity?.SetStatus(ActivityStatusCode.Error, ex.Message);
                    dispatchActivity?.AddException(ex);
                    await ObserveDispatchCompletedAsync(
                        record,
                        DispatchResult.RetryableFailure,
                        dispatchStopwatch.Elapsed,
                        ex,
                        CancellationToken.None)
                        .ConfigureAwait(false);
                    await outboxStore
                        .MarkAsync(record.OutboxRecordId, record.DispatchAttempt, OutboxRecordState.Retryable, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
        }
        catch
        {
            await OutboxClaimCleanup.ReleaseOutstandingAsync(outboxStore, records.Skip(index)).ConfigureAwait(false);
            throw;
        }

        activity?.SetTag(OrcaCoreDiagnostics.OutboxDispatchedCountKey, dispatched);
        if (observer is not null)
        {
            try
            {
                await observer
                    .OnPumpCompletedAsync(
                        new OutboxPumpObservation(
                            records.Count,
                            dispatchAttempts,
                            successes,
                            retryableFailures,
                            permanentFailures),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
            }
        }

        return dispatched;
    }

    private async ValueTask ObserveDispatchCompletedAsync(
        OutboxWrite record,
        DispatchResult result,
        TimeSpan duration,
        Exception? exception,
        CancellationToken cancellationToken)
    {
        if (observer is null)
        {
            return;
        }

        try
        {
            await observer
                .OnDispatchCompletedAsync(
                    new OutboxDispatchObservation(
                        record.Kind,
                        record.OutboxRecordId,
                        record.DispatchAttempt,
                        result,
                        duration,
                        exception),
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
        }
    }

    private static OutboxRecordState ToState(DispatchResult result)
    {
        return result switch
        {
            DispatchResult.Success => OutboxRecordState.Dispatched,
            DispatchResult.RetryableFailure => OutboxRecordState.Retryable,
            DispatchResult.PermanentFailure => OutboxRecordState.Poisoned,
            _ => throw new UnreachableException()
        };
    }

    private static string ToResultTag(DispatchResult result)
    {
        return result switch
        {
            DispatchResult.Success => OrcaCoreDiagnostics.SuccessDispatchResult,
            DispatchResult.RetryableFailure => OrcaCoreDiagnostics.RetryableDispatchResult,
            DispatchResult.PermanentFailure => OrcaCoreDiagnostics.PermanentDispatchResult,
            _ => throw new UnreachableException()
        };
    }
}
