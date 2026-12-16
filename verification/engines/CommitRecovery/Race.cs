using OrcaCore.Abstractions.Providers;

namespace CommitRecovery;

internal static class Race
{
    internal static async Task AllAsync(IWorkflowEventStore first, IWorkflowEventStore second, Evidence evidence, CancellationToken token)
    {
        foreach (var visit in new[] { 1, 2, 3 })
        foreach (var winner in new[] { false, true })
            await RunAsync(first, second, evidence, visit, winner, token);
    }

    private static async Task RunAsync(IWorkflowEventStore first, IWorkflowEventStore second, Evidence evidence,
        int visit, bool replacementWins, CancellationToken token)
    {
        // Force both engines to prepare the same visit before either can append.
        var arrived = new TaskCompletionSource<InstanceId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conflict = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var gates = CancellationTokenSource.CreateLinkedTokenSource(token);
        gates.CancelAfter(TimeSpan.FromSeconds(45));
        var writes = new List<Write>();

        async Task Gate(ProviderCommitBatch batch, bool after, bool replacement)
        {
            if (batch.ExpectedVersion.Value != visit * 2) return;
            bool wins = replacement == replacementWins;
            if (!after)
            {
                if (replacement) competing.SetResult();
                else arrived.SetResult(batch.StreamId.InstanceId);
                await (wins ? competing : committed).Task.WaitAsync(gates.Token);
                return;
            }
            if (!wins) throw new InvalidDataException("Delayed writer committed");
            committed.SetResult();
            await resume.Task.WaitAsync(gates.Token);
        }

        Task HoldConflict()
        {
            conflict.SetResult();
            return done.Task.WaitAsync(gates.Token);
        }

        using var a = new Worker(first) { Writes = writes, OnConflict = HoldConflict, Boundary = (batch, after, _) => Gate(batch, after, false) };
        using var b = new Worker(second) { Writes = writes, OnConflict = HoldConflict, Boundary = (batch, after, _) => Gate(batch, after, true) };
        var original = a.StartAsync(gates.Token);
        Task replacement = Task.CompletedTask;
        InstanceId id;
        try
        {
            if (await Task.WhenAny(original, arrived.Task).WaitAsync(gates.Token) == original)
                throw new InvalidDataException($"First worker missed gate for {await original}");
            id = await arrived.Task;
            replacement = b.DriveAsync(id, gates.Token);
            Task winner = replacementWins ? replacement : original;
            var firstResult = await Task.WhenAny(winner, replacementWins ? original : replacement, conflict.Task)
                .WaitAsync(gates.Token);
            if (firstResult != conflict.Task)
            {
                await firstResult;
                throw new InvalidDataException("Worker exited before conflict");
            }
            if (!committed.Task.IsCompletedSuccessfully || writes[^1] != new Write(visit * 2, visit, 0))
                throw new InvalidDataException("Wrong stale writer result");
            await evidence.CheckAsync(second, id, writes, false);
            resume.SetResult();
            await winner.WaitAsync(gates.Token);
            done.SetResult();
            await Task.WhenAll(original, replacement).WaitAsync(gates.Token);
        }
        finally
        {
            await gates.CancelAsync();
            try { await Task.WhenAll(original, replacement).WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception) when (!done.Task.IsCompleted) { /* Preserve the original failure. */ }
        }
        if (writes.Count(w => w.Result == 0) != 1) throw new InvalidDataException("Unexpected contention");
        await evidence.FinishAsync(a, first, id, writes, a.Attempts.Concat(b.Attempts), visit);
        await evidence.CheckAsync(second, id, writes, true);
        Console.WriteLine($"Visit {visit}, {(replacementWins ? "replacement" : "original")} won. One conflict and one committed visit.");
    }
}
