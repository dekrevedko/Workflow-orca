namespace OrcaCore.Engine.Durable;

internal sealed partial class DurableWorkflowDefinitionRegistry
{
    private static readonly TimeSpan ObservationRecheckInterval = TimeSpan.FromSeconds(1);

    private ValueTask<WorkflowInstanceSnapshot> WaitForTerminalAsync(
        InstanceBinding binding, CancellationToken cancellationToken) =>
        ObserveAsync(binding, ReadTerminalAsync, cancellationToken);

    private async ValueTask<WorkflowInstanceSnapshot?> ReadTerminalAsync(
        InstanceBinding binding, CancellationToken token)
    {
        var projection = await GetProjectionAsync(binding.InstanceId, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!IsTerminal(projection.Status)) return null;

        // Use the same observation for status and details. Pending probes never need history or output.
        var snapshot = await MaterializeSnapshotAsync(binding, projection, token).ConfigureAwait(false);
        return IsTerminal(snapshot.Status) ? snapshot : null;
    }

    private async ValueTask<TOutput> WaitForOutputAsync<TOutput>(
        InstanceBinding binding, CancellationToken cancellationToken)
    {
        var output = await ObserveAsync(binding, ReadFinalOutputAsync<TOutput>, cancellationToken).ConfigureAwait(false);
        if (output is WorkflowOutputResult<TOutput>.Available available) return available.Output;
        var unavailable = (WorkflowOutputResult<TOutput>.Unavailable)output;
        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.OutputUnavailable(unavailable.Status, unavailable.Failure);
    }

    private async ValueTask<WorkflowOutputResult<TOutput>?> ReadFinalOutputAsync<TOutput>(
        InstanceBinding binding, CancellationToken token)
    {
        var result = await GetOutputAsync<TOutput>(binding, token).ConfigureAwait(false);
        return result is WorkflowOutputResult<TOutput>.Pending ? null : result;
    }

    // A null probe result means pending. Only a committed read may select the result.
    private async ValueTask<TResult> ObserveAsync<TResult>(
        InstanceBinding binding,
        Func<InstanceBinding, CancellationToken, ValueTask<TResult?>> probe,
        CancellationToken cancellationToken) where TResult : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, notifications.Stopping);
        var token = lifetime.Token;
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnCommitted(InstanceId instanceId)
        {
            if (instanceId.Equals(binding.InstanceId))
            {
                Volatile.Read(ref signal).TrySetResult();
            }
        }

        notifications.InstanceCommitted += OnCommitted;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var result = await probe(binding, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (result is not null) return result;

                // A remote commit has no local hint. A one-shot timer and matching local
                // hints share this signal so a slow read cannot accumulate refreshes.
                using var timer = timeProvider.CreateTimer(
                    static state => ((TaskCompletionSource)state!).TrySetResult(),
                    signal, ObservationRecheckInterval, Timeout.InfiniteTimeSpan);
                await signal.Task.WaitAsync(token).ConfigureAwait(false);

                // Publish the next signal before reading again. A hint that selected the
                // previous signal is covered by the next authoritative read.
                Interlocked.Exchange(ref signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            }
        }
        catch (OperationCanceledException error) when (cancellationToken.IsCancellationRequested &&
            (error.CancellationToken == token || !error.CancellationToken.CanBeCanceled))
        {
            throw new OperationCanceledException(error.Message, error, cancellationToken);
        }
        finally
        {
            notifications.InstanceCommitted -= OnCommitted;
        }
    }
}
