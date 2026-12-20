using System.Diagnostics;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using Fact = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Verification.RecoveryProperties;

internal sealed class LeanReplay(Process process)
{
    private int histories;
    private int comparisons;
    private int controls;

    internal static async Task<int> RunAsync(string executable)
    {
        using var child = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable), "--runtime")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
        }) ?? throw new InvalidOperationException("Cannot start Lean checker");
        var checker = new LeanReplay(child);
        try
        {
            foreach (var point in Enum.GetValues<RestartPoint>())
            foreach (var cancel in new[] { false, true })
            foreach (var delay in new[] { 1, 30 })
                await DurableRecovery.CompareLeanAsync(new RecoveryTrace(point, delay, delay == 1 ? 1 : 5, cancel), checker);
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        if (child.ExitCode != 0 || checker.histories != 24)
            throw new InvalidDataException("Incomplete durable replay comparison");
        Console.WriteLine($"Lean matched {checker.histories} histories, {checker.comparisons} projections and rejected {checker.controls} corruptions.");
        return 0;
    }

    internal async Task CompareAsync(IWorkflowEventStore store, IReadOnlyList<Fact> history,
        CheckpointWrite opening, CheckpointWrite retry)
    {
        var codes = history.Select(Code).ToArray();
        var id = opening.InstanceId;
        if (opening.StreamVersion.Value != 2 || retry.StreamVersion.Value != 6 ||
            codes.Count(c => c == 8) != 1 || codes[^1] is not (12 or 13))
            throw new InvalidDataException($"Unexpected cuts or terminal journal: {opening.StreamVersion}, {retry.StreamVersion}, [{string.Join(",", codes)}]");

        var final = (await store.LoadCheckpointAsync(id, CancellationToken.None)).Value;
        if (final.StreamVersion.Value != history.Count)
            throw new InvalidDataException("Terminal checkpoint did not capture the committed head");
        foreach (var saved in new CheckpointWrite?[] { null, opening, retry, final })
        {
            var checkpoint = saved is null ? null : DurableCheckpointMapper.ToAggregateCheckpoint(saved);
            var cursor = saved?.StreamVersion ?? StreamVersion.Empty;
            var cut = checked((int)cursor.Value);
            var tail = await store.LoadTailAsync(new WorkflowStreamId(id), cursor, CancellationToken.None);
            if (!tail.Select(Code).SequenceEqual(codes.Skip(cut)))
                throw new InvalidDataException($"Incorrect provider tail after version {cut}");
            for (var count = 0; count <= tail.Count; count++)
            {
                var aggregate = DurableWorkflowAggregate.Rehydrate(id, checkpoint, tail.Take(count));
                var prefix = codes[..(cut + count)];
                var expected = await QueryAsync(cut, cut, prefix);
                int[] actual =
                [
                    checked((int)aggregate.StreamVersion.Value),
                    aggregate.Status switch
                    {
                        null => 0, WorkflowInstanceStatus.Running => 1, WorkflowInstanceStatus.Waiting => 2,
                        WorkflowInstanceStatus.CancellationRequested => 3, WorkflowInstanceStatus.Completed => 4,
                        WorkflowInstanceStatus.Cancelled => 5, _ => throw new InvalidDataException("Unknown status")
                    },
                    aggregate.WaitState.ActiveWaits.Count, aggregate.WaitState.PendingResumes.Count,
                    aggregate.TimerState.ActiveTimers.Count, prefix.Count(c => c == 8),
                    aggregate.OutcomeName switch { null => 0, "recovered" => 1, _ => throw new InvalidDataException("Unexpected outcome") }
                ];
                if (!actual.SequenceEqual(expected))
                    throw new InvalidDataException($"Cut {cut}, facts [{string.Join(",", prefix)}]: Lean [{string.Join(",", expected)}], engine [{string.Join(",", actual)}]");
                comparisons++;
            }
        }

        var step = Array.IndexOf(codes, 8);
        await RejectAsync(2, 2, [.. codes[..step], .. codes[(step + 1)..]]);
        await RejectAsync(2, 2, [.. codes[..step], 8, .. codes[step..]]);
        await RejectAsync(2, 2, [.. codes[..(step - 1)], .. codes[step..]]);
        await RejectAsync(2, 2, [.. codes[..(step - 1)], 8, codes[step - 1], .. codes[(step + 1)..]]);
        // A delayed writer still holds the version just before the business step.
        // Reusing the captured event must fail without changing the journal.
        var losing = new ProviderCommitBatch
        {
            StreamId = new WorkflowStreamId(id),
            ExpectedVersion = new StreamVersion(step),
            Events = [history[step]]
        };
        var conflict = await store.AppendAsync(losing, CancellationToken.None);
        var expectedConflict = EventStoreConflict.ExpectedVersionMismatch(
            losing.ExpectedVersion, new StreamVersion(history.Count));
        if (!conflict.IsFailure || conflict.Error.Message != expectedConflict.Error.Message ||
            !(await store.LoadTailAsync(losing.StreamId, StreamVersion.Empty, CancellationToken.None)).SequenceEqual(history))
            throw new InvalidDataException("Stale completion did not preserve the winning history");
        await RejectAsync(codes.Length, step, [.. codes, 8]);
        await RejectAsync(6, 5, codes);
        await RejectAsync(6, 6, [.. codes, codes[^1]]);
        histories++;
    }

    private async Task RejectAsync(int cut, int expected, int[] facts)
    {
        if (await QueryAsync(cut, expected, facts) is not [-1])
            throw new InvalidDataException($"Accepted corrupt trace at {cut}/{expected}: {string.Join(",", facts)}");
        controls++;
    }

    private async Task<int[]> QueryAsync(int cut, int expected, int[] facts)
    {
        int[] request = [17, cut, expected, .. facts];
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        var reply = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        return JsonSerializer.Deserialize<int[]>(reply ?? throw new EndOfStreamException()) ?? throw new InvalidDataException();
    }

    private static int Code(Fact fact) => fact switch
    {
        WorkflowStartedEvent => 0,
        WorkflowWaitRegisteredEvent => 1,
        WorkflowWaitMatchedEvent => 2,
        WorkflowExecutionPositionChangedEvent => 3,
        WorkflowTimerScheduledEvent => 4,
        WorkflowResumeConsumedEvent => 5,
        WorkflowTimerFiredEvent => 6,
        WorkflowStepCompletedEvent { StepPath: "owned-suspension-recovery" } => 7,
        WorkflowStepCompletedEvent { StepPath: "root/2" } => 8,
        WorkflowCompletedEvent => 9,
        WorkflowCancellationRequestedEvent => 10,
        WorkflowWaitCancelledEvent => 11,
        WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Completed } => 12,
        WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Cancelled } => 13,
        _ => throw new InvalidDataException($"Unmodeled fact: {fact.GetType().Name}")
    };
}
