namespace OrcaCore.Integration.Tests.RealWorld;

internal readonly record struct FanoutProgress(int Receipts, int Returned, bool Merged, bool Terminal)
{
    internal static async Task<FanoutProgress> WaitAsync(
        Func<CancellationToken, Task<FanoutProgress>> read, TimeProvider clock, CancellationToken token)
    {
        var window = TimeSpan.FromSeconds(22);
        using var idle = new CancellationTokenSource(window, clock);
        using var observation = CancellationTokenSource.CreateLinkedTokenSource(token, idle.Token);
        using var ticks = new PeriodicTimer(TimeSpan.FromSeconds(1), clock);
        var last = default(FanoutProgress);
        try
        {
            while (true)
            {
                var current = await read(observation.Token);
                observation.Token.ThrowIfCancellationRequested();
                if (current.Terminal) return current;
                if (current.Receipts > last.Receipts || current.Returned > last.Returned ||
                    (current.Merged && !last.Merged))
                    idle.CancelAfter(window);
                last = current;
                await ticks.WaitForNextTickAsync(observation.Token);
            }
        }
        catch (OperationCanceledException) when (idle.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException($"No committed fanout progress for {window}. Last observation {last}.");
        }
    }
}
