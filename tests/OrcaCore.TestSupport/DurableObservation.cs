namespace OrcaCore.TestSupport;

/// <summary>Observes committed progress in tests that run live Durable hosts.</summary>
public static class DurableObservation
{
    /// <summary>Returns the first observed terminal snapshot regardless of outcome.</summary>
    public static Task<WorkflowInstanceSnapshot> ReadTerminalAsync(
        WorkflowInstanceHandle instance, CancellationToken cancellationToken) =>
        ReadUntilAsync(instance, static _ => false, cancellationToken);

    /// <summary>Returns the first matching snapshot. Any terminal outcome ends observation, even an unexpected one.</summary>
    public static async Task<WorkflowInstanceSnapshot> ReadUntilAsync(
        WorkflowInstanceHandle instance,
        Func<WorkflowInstanceSnapshot, bool> milestone,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        WorkflowInstanceSnapshot? last = null;
        try
        {
            while (true)
            {
                last = await instance.GetSnapshotAsync(deadline.Token);
                if (last.CompletedAt.HasValue || milestone(last))
                    return last;

                await Task.Delay(TimeSpan.FromMilliseconds(20), TimeProvider.System, deadline.Token);
            }
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"No expected progress for {instance.InstanceId}. Last status {last?.Status}, active waits {last?.ActiveWaits.Count}.", ex);
        }
    }
}
