using OrcaCore.Core.Internal;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed partial class InMemoryExecutionStateAdapter<TState>
{
    // The reader owns the instruction and all mutations. The evaluator owns only
    // a private input and its physical lease, including after a forced fence.
    private async Task<TResult> EvaluateAsync<TResult>(
        WorkflowInstance<TState> instance, Func<TState, TResult> evaluate)
    {
        var lifetime = instance.Lifetime;
        var source = instance.State;
        var lease = lifetime.Own();
        var physical = Task.Run(() =>
        {
            using (lease)
            using (new AuthoredInvocation(lifetime))
            {
                var copy = (TState)CoreWorkflowValueCodec.Detach(source, typeof(TState))!;
                var result = evaluate(copy);
                return (Value: result, ReturnedAt: timeProvider.GetUtcNow());
            }
        }, CancellationToken.None);

        await ObserveUntilDeadlineAsync(instance, physical).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        if (!lifetime.IsTerminal && lifetime.WorkflowDeadline is { } end &&
            (now >= end || physical.IsCompletedSuccessfully && physical.Result.ReturnedAt >= end))
            onSnapshotCommitted(instance.Timeout(end, now));
        if (!lifetime.IsTerminal && instance.IsCancellationRequested)
            onSnapshotCommitted(instance.Cancel(now));
        if (lifetime.IsTerminal)
        {
            lifetime.ObserveFencedInvocation(physical, CancellationToken.None);
            return default!;
        }
        return (await physical.ConfigureAwait(false)).Value;
    }

    private async Task ObserveUntilDeadlineAsync(WorkflowInstance<TState> instance, Task physical)
    {
        do
        {
            Task wake = physical;
            if (!physical.IsCompleted && workflowAlarm is { } alarm)
            {
                var observedAt = timeProvider.GetUtcNow();
                if (observedAt >= alarm.FireAt)
                {
                    onSnapshotCommitted(instance.Timeout(alarm.FireAt, observedAt));
                    return;
                }
                wake = Task.WhenAny(physical, alarm.ObserveDue(timeProvider));
            }
            await yieldContinuationScheduler.ObserveInvocationAsync(instance, wake).ConfigureAwait(false);
        }
        while (!physical.IsCompleted && !instance.Lifetime.IsTerminal);
        if (!instance.Lifetime.IsTerminal && instance.Lifetime.WorkflowDeadline is { } deadline)
        {
            var now = timeProvider.GetUtcNow();
            if (now >= deadline)
                onSnapshotCommitted(instance.Timeout(deadline, now));
        }
    }

    private static async Task ObserveLateAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* Fenced work cannot replace the elected outcome. */ }
    }
}
