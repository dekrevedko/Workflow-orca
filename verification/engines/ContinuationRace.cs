using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using State = OrcaCore.Abstractions.Providers.OutboxRecordState;

namespace OrcaCore.Verification;

// D03: the stream version fences progression. Claim attempts independently fence disposition.
internal static class ContinuationRace
{
    public static async Task<bool> RunAsync(IWorkflowEventStore events, IWorkflowOutboxStore outbox,
        ITimerScheduler timers, int leaseSeconds, bool release, Guid identity, CancellationToken token, bool control = false)
    {
        var stream = new WorkflowStreamId(InstanceId.Parse(identity.ToString()));
        var id = new OutboxRecordId(identity);
        var epoch = DateTimeOffset.UnixEpoch;
        var start = new WorkflowStartedEvent
        {
            EventId = EventId.Create(identity.ToString()), InstanceId = stream.InstanceId,
            CommandId = new CommandId(identity), CausationId = new CausationId(identity), OccurredAt = epoch,
            DefinitionId = DefinitionId.Parse(identity.ToString()), DefinitionVersion = DefinitionVersion.Initial
        };
        var result = await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Events = [start],
            OutboxRecords = [new OutboxWrite(id, OutboxKinds.Continue, [1])]
        }, token);
        Require(result.IsSuccess && result.Value.NewVersion.Value == 1, "Expected one starting event");

        async Task<ProviderCommitBatch> Prepare(int attempt)
        {
            var at = epoch.AddSeconds((attempt - 1) * leaseSeconds);
            CertificationClaimAdapter.SetProviderTime(outbox, at);
            var row = (await outbox.ClaimAsync(new OutboxClaimRequest(1, at, TimeSpan.FromSeconds(leaseSeconds)), token)).Single();
            Require(row.OutboxRecordId == id && row.DispatchAttempt == attempt, "Unexpected claim identity");
            var read = await events.LoadTailAsync(stream, StreamVersion.Empty, token);
            Require(read.Count == 1 && read[0] == start, "Owners must read the same start");
            var bytes = identity.ToByteArray();
            bytes[0] ^= (byte)attempt;
            var effect = new Guid(bytes);
            return new ProviderCommitBatch
            {
                StreamId = stream, ExpectedVersion = new StreamVersion(read.Count),
                OutboxRecords = [new OutboxWrite(new OutboxRecordId(effect), OutboxKinds.WorkflowEvent, [(byte)attempt])],
                TimerSchedules = [new TimerScheduleRequest
                {
                    TimerId = new TimerId(effect), InstanceId = stream.InstanceId,
                    CommandId = new CommandId(effect), FireAt = epoch.AddMinutes(2), WakeupName = "continuation"
                }],
                Events = [new WorkflowStepCompletedEvent
                {
                    EventId = EventId.Create($"{identity}-{attempt}"), CommandId = new CommandId(effect),
                    CausationId = new CausationId(identity), InstanceId = stream.InstanceId,
                    OccurredAt = at, StepPath = "continuation"
                }]
            };
        }

        var first = await Prepare(1);
        var second = await Prepare(2);
        var oldWrite = Task.Run(() => events.AppendAsync(first, token));
        var newWrite = Task.Run(() => events.AppendAsync(second, token));
        var a = await oldWrite;
        var b = await newWrite;
        Require(a.IsSuccess != b.IsSuccess, "Expected one logical completion");
        var winner = a.IsSuccess ? first : second;
        Require((a.IsSuccess ? a : b).Value.NewVersion.Value == 2 &&
            (a.IsFailure ? a : b).Error is WorkflowConcurrencyException, "Expected version 2 and one conflict");

        var due = epoch.AddMinutes(2);
        var external = await outbox.ClaimAsync(new OutboxClaimRequest(2, due, TimeSpan.FromMinutes(1))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent)
        }, token);
        var expected = winner.OutboxRecords[0];
        Require(external.Count == 1 && external[0].OutboxRecordId == expected.OutboxRecordId &&
            external[0].Payload.SequenceEqual(expected.Payload), "Expected only the winning outbox write");
        Require(await outbox.MarkAsync(expected.OutboxRecordId, external[0].DispatchAttempt, State.Dispatched, token),
            "Could not settle external record");


        if (control) await outbox.MarkAsync(id, 2, State.Dispatched, token);
        var stale = Task.Run(() => release ? outbox.ReleaseAsync(id, 1, token)
            : outbox.MarkAsync(id, 1, State.Retryable, token));
        var current = Task.Run(() => outbox.MarkAsync(id, 2, State.Dispatched, token));
        var applied = await stale;
        Require(await current && !applied, "Only the replacement may settle");
        Require(!await outbox.MarkAsync(id, 1, State.Dispatched, token), "Stale terminal replay applied");
        var snapshot = await outbox.GetDispatchSnapshotAsync(id, token);
        Require(snapshot.HasValue && snapshot.Value.State == State.Dispatched, "Expected terminal outbox");
        // The second continuation lease must still be live when it settles.
        // Advance the provider to the winning timer's due time only afterwards.
        CertificationClaimAdapter.SetProviderTime(outbox, due);
        var wakeups = await CertificationClaimAdapter.ClaimTimersAsync(timers, 2, TimeSpan.FromMinutes(1), token);
        Require(wakeups.Count == 1 && wakeups[0].Command.TimerId == winner.TimerSchedules[0].TimerId &&
            wakeups[0].Command.CommandId == winner.TimerSchedules[0].CommandId, "Expected only the winning timer");
        Require(await wakeups[0].CompleteAsync(token), "The winning timer claim did not settle");
        var tail = await events.LoadTailAsync(stream, StreamVersion.Empty, token);
        Require(tail.Count == 2 && tail[0] == start && tail[1] == winner.Events[0], "Unexpected committed history");
        return a.IsSuccess;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
