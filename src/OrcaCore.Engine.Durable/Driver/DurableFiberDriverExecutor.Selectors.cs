using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private sealed class SelectorStopped(DurableSegmentResult result) : OperationCanceledException
    {
        internal DurableSegmentResult Result => result;
    }

    private sealed class SelectorObservationFailed(Exception error)
        : OperationCanceledException("Selector authority observation failed.", error);

    // One local invocation per instance, including a fenced synchronous prefix.
    // The callback receives only the current segment's private state. On retirement
    // discard that segment and reload the previous committed checkpoint.
    private static async ValueTask<TResult> SelectAsync<TResult>(
        DurableDriverContext context,
        StructuredExecutionState execution,
        Func<TResult> selector,
        CancellationToken token)
    {
        var runtime = context.Processor.Runtime;
        var owner = DurableInstanceOwner.For(context.InstanceId);
        var scope = runtime.TryEnterStep(context.InstanceId, token, waitingForCapacity: true)
            ?? throw new SelectorStopped(LocalAdmissionBusy());
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(scope.Token);
        var callbackToken = wake.Token;
        // Grant polling is a host concern, independent of the application's
        // virtual clock. A real workflow deadline uses the runtime timer seam.
        var monitorClock = execution.WorkflowDeadline.HasValue ? context.TimeProvider : TimeProvider.System;
        Task<TResult>? work = null;
        try
        {
            var interval = await ObserveAsync().ConfigureAwait(false);
            var tick = Task.Delay(interval, monitorClock, callbackToken);
            work = Task.Run(() => DurableInstanceOwner.WithinAsync(null, () =>
            {
                callbackToken.ThrowIfCancellationRequested();
                return Task.FromResult(selector());
            }), CancellationToken.None);
            while (true)
            {
                await Task.WhenAny(work, tick).ConfigureAwait(false);
                interval = await ObserveAsync().ConfigureAwait(false);
                if (work.IsCompleted) return await work.ConfigureAwait(false);
                tick = Task.Delay(interval, monitorClock, callbackToken);
            }
        }
        finally
        {
            await wake.CancelAsync().ConfigureAwait(false);
            if (work is { IsCompleted: false })
            {
                OrcaCoreDurableDiagnostics.TrackFencedBody(work);
                runtime.RetainPhysical(work.ContinueWith(completed =>
                {
                    _ = completed.Exception;
                    scope.Dispose();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default));
            }
            else
            {
                _ = work?.Exception;
                scope.Dispose();
            }
        }

        async ValueTask<TimeSpan> ObserveAsync()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (!context.CanEnter(owner))
                    throw new SelectorStopped(new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                        "The worker no longer supports this activation.", CommittedProgress: false));
                if (scope.OperatorCancellationRequested || owner?.Retired == true)
                    throw new SelectorStopped(new DurableSegmentResult(DurableSegmentOutcome.Conflict,
                        "A selector was stopped by lifecycle control."));
                var interval = Timeout.InfiniteTimeSpan;
                if (owner is not null && runtime.Authority is { } authority)
                {
                    var live = await authority.UpdateAuthorityAsync(context.InstanceId.Value,
                        (row, now) => row.Owns(owner.Grant, now) && !row.Terminal &&
                            row.Control == InstanceControl.None, token).ConfigureAwait(false);
                    if (!live)
                        throw new SelectorStopped(new DurableSegmentResult(DurableSegmentOutcome.BudgetExhausted,
                            "Selector authority was superseded.", CommittedProgress: false));
                    owner.Pulse();
                    interval = TimeSpan.FromSeconds(1);
                }

                if (execution.WorkflowDeadline is not { } end) return interval;
                var observed = await DecisionTimeAsync(context, token).ConfigureAwait(false);
                if (observed >= end)
                {
                    // Timed Init precedes the first position checkpoint. Every
                    // later selector must time out from the last durable copy.
                    if (execution.WorkflowDeadlineTimerId is null)
                        throw new SelectorStopped(await TimeoutWorkflowAsync(context, end,
                            context.Aggregate.StreamVersion, null, false, observed).ConfigureAwait(false));
                    var expired = await context.ObserveCommitAsync(context.Processor.ExpireWorkflowAsync(
                        context.InstanceId, observed, CancellationToken.None)).ConfigureAwait(false);
                    throw new SelectorStopped(expired.Outcome == DurableCommandOutcome.Committed
                        ? DurableSegmentResult.Terminal : Conflict(expired));
                }

                var due = ExecutionDeadline.NextWake(end - observed);
                if (due < TimeSpan.FromMilliseconds(1)) due = TimeSpan.FromMilliseconds(1);
                return interval == Timeout.InfiniteTimeSpan || due < interval ? due : interval;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                throw new SelectorObservationFailed(error);
            }
        }
    }
}
