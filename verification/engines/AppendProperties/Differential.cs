using FsCheck.Fluent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.ProviderCertification;
using State = OrcaCore.Abstractions.Providers.OutboxRecordState;

namespace OrcaCore.Verification;

internal static class Differential
{
    private sealed record Plan(int Seconds, int Replays, bool TimerFirst, bool Retry, bool Poison);

    internal static int Run(string[] args, Dictionary<string, ServiceProvider> providers, CancellationToken token)
    {
        var bit = Gen.Elements(false, true);
        var plans = Arb.From(
            from seconds in Gen.Choose(2, 60)
            from repeats in Gen.Choose(1, 4)
            from first in bit from retry in bit from poison in bit
            select new Plan(seconds, repeats, first, retry, poison),
            // Store-wide claim queues can retain work when a case fails. Never shrink on dirty databases.
            p => providers.Count == 1 && p.Seconds > 1 ? [p with { Seconds = 1, Replays = 1 }] : Array.Empty<Plan>());
        return TraceRunner.Run(args, "provider prefixes", plans, async (p, control) =>
        {
            await using var memory = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var identity = Guid.NewGuid();
            List<string>? reference = null;
            foreach (var (name, services) in providers)
            {
                try
                {
                    var trace = await CompareAsync(name == "InMemory" ? memory : services, identity, p, token);
                    reference ??= [.. trace];
                    if (control && name == providers.Keys.Last()) trace[1] += " orphan";
                    for (int i = 0; i < Math.Max(reference.Count, trace.Count); i++)
                        if (reference.ElementAtOrDefault(i) != trace.ElementAtOrDefault(i))
                            return $"{name} divergent prefix {i}: {reference.ElementAtOrDefault(i)} vs {trace.ElementAtOrDefault(i)}";
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { return $"{name} {ex}"; }
            }
            return null;
        }, "Negative control adds an orphan to the rejected prefix.", cases: providers.Count > 1 ? 12 : 100);
    }

    private static async Task<List<string>> CompareAsync(IServiceProvider services, Guid id, Plan p, CancellationToken token)
    {
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var inbox = services.GetRequiredService<IWorkflowInboxStore>();
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        var timers = services.GetRequiredService<ITimerScheduler>();
        var stream = new WorkflowStreamId(InstanceId.Parse(id.ToString()));
        var input = EventId.Create($"in-{id}");
        var output = new OutboxRecordId(id);
        var fingerprint = $"paid-{id}";
        var now = DateTimeOffset.UnixEpoch;
        var lease = TimeSpan.FromSeconds(p.Seconds);
        var due = now + lease;
        var trace = new List<string>();
        var start = new WorkflowStartedEvent
        {
            EventId = EventId.Create($"start-{id}"), InstanceId = stream.InstanceId,
            CommandId = new(id), CausationId = new(id), OccurredAt = now,
            DefinitionId = DefinitionId.Parse(id.ToString()), DefinitionVersion = DefinitionVersion.Initial
        };
        var applied = new WorkflowStepCompletedEvent
        {
            EventId = EventId.Create($"apply-{id}"), InstanceId = stream.InstanceId,
            CommandId = new(id), CausationId = new(id), OccurredAt = now, StepPath = "invoice"
        };
        var accept = new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = StreamVersion.Empty, Events = [start],
            Checkpoint = new(stream.InstanceId, new(1), "test", [1]),
            InboxOperations = [new InboxWrite(input, InboxRecordState.Received)
            {
                EnvelopeFingerprint = fingerprint, Envelope = new DurableEventEnvelope
                {
                    EventId = input, EventName = "paid", EventContractVersion = 1,
                    CorrelationId = CorrelationId.Create("invoice"), OccurredAt = now,
                    Route = new DurableEventRouteEnvelope { Kind = "direct", InstanceId = stream.InstanceId }
                }
            }]
        };
        var commit = new ProviderCommitBatch
        {
            StreamId = stream, ExpectedVersion = new(1), Events = [applied],
            Checkpoint = new(stream.InstanceId, new(2), "test", [2]),
            InboxOperations = [new InboxWrite(input, InboxRecordState.Applied) { ExpectedState = InboxRecordState.Received }],
            OutboxRecords = [new OutboxWrite(output, OutboxKinds.WorkflowEvent, id.ToByteArray())],
            TimerSchedules = [new TimerScheduleRequest
            {
                TimerId = new(id), InstanceId = stream.InstanceId, CommandId = new(id), FireAt = due, WakeupName = "invoice"
            }]
        };

        async Task Observe(string op, int head, State? state)
        {
            var events = await store.LoadTailAsync(stream, StreamVersion.Empty, token);
            var cp = (await store.LoadCheckpointAsync(stream.InstanceId, token)).Value;
            var row = (await inbox.GetByEventIdAsync(input, token)).Value;
            var effect = await outbox.GetDispatchSnapshotAsync(output, token);
            var actual = effect.HasValue ? effect.Value.State : (State?)null;
            var line = $"{op} {events.Count} {cp.StreamVersion.Value} {Convert.ToHexString(cp.Payload)} {row.State} {actual}";
            if (events.Count != head || events[0] != start || (head == 2 && events[1] != applied) ||
                cp.StreamVersion.Value != head || !cp.Payload.SequenceEqual(new byte[] { (byte)head }) ||
                row.State != (head == 1 ? InboxRecordState.Received : InboxRecordState.Applied) ||
                !stream.InstanceId.Equals(row.InstanceId) || row.EnvelopeFingerprint != fingerprint ||
                !input.Equals(row.Envelope?.EventId) || actual != state ||
                (effect.HasValue && (effect.Value.PoisonCode != (state == State.Poisoned ? "terminal" : null) ||
                                      effect.Value.PoisonDetail != (state == State.Poisoned ? "retained" : null))))
                throw new InvalidDataException($"Unexpected prefix {line}");
            trace.Add(line);
        }

        async Task Append(ProviderCommitBatch batch, int head, bool conflict)
        {
            var result = await store.AppendAsync(batch, token);
            if (result.IsFailure ? !conflict || result.Error is not WorkflowConcurrencyException
                                 : conflict || result.Value.NewVersion.Value != head)
                throw new InvalidDataException($"Append at {head} expected conflict={conflict}");
            await Observe(result.IsFailure ? "conflict" : "accepted", head, head == 1 ? null : State.Pending);
        }

        async Task Timer(DateTimeOffset at, bool expected)
        {
            CertificationClaimAdapter.SetProviderTime(outbox, at);
            var rows = await CertificationClaimAdapter.ClaimTimersAsync(timers, 2, lease, token);
            if (rows.Count != (expected ? 1 : 0) || expected &&
                (rows[0].Command.TimerId != new TimerId(id) || rows[0].Command.CommandId != new CommandId(id)))
                throw new InvalidDataException($"Timer at {at} expected={expected}");
            trace.Add($"timer {rows.Count}");
            if (expected && !await rows[0].CompleteAsync(token))
                throw new InvalidDataException("Current timer claim failed to settle.");
        }

        async Task Claim(DateTimeOffset at, int attempt)
        {
            CertificationClaimAdapter.SetProviderTime(outbox, at);
            var rows = await outbox.ClaimAsync(new OutboxClaimRequest(2, at, lease)
                { KindSelector = OutboxKindSelector.Including(OutboxKinds.WorkflowEvent) }, token);
            if (rows.Count != (attempt == 0 ? 0 : 1) || attempt > 0 &&
                (rows[0].DispatchAttempt != attempt || rows[0].OutboxRecordId != output ||
                 !rows[0].Payload.SequenceEqual(id.ToByteArray())))
                throw new InvalidDataException($"Claim at {at} expected attempt={attempt}");
            trace.Add($"claim {rows.SingleOrDefault()?.DispatchAttempt}");
        }

        await Append(accept, 1, false);
        await Append(commit with { ExpectedVersion = StreamVersion.Empty }, 1, true);
        // The stream version is current. Only the inbox precondition should reject this batch.
        await Append(commit with
        {
            InboxOperations = [commit.InboxOperations.Single() with { ExpectedState = InboxRecordState.Applied }]
        }, 1, true);
        await Timer(due, false);
        await Claim(due, 0);
        await Append(commit, 2, false);
        for (int i = 0; i < p.Replays; i++) await Append(commit, 2, true);
        await Timer(due.AddMilliseconds(-1), false);
        await Claim(now, 1);
        await Observe("first", 2, State.Claimed);
        await Claim(due.AddMilliseconds(-1), 0);
        if (p.TimerFirst) await Timer(due, true);
        await Claim(due, 2);
        if (await outbox.ReleaseAsync(output, 1, token)) throw new InvalidDataException("Stale release");
        await Observe("replacement", 2, State.Claimed);
        if (p.Retry)
        {
            if (!await outbox.MarkAsync(output, 2, State.Retryable, token)) throw new InvalidDataException("Retry");
            await Observe("retry", 2, State.Retryable);
            await Claim(due, 3);
        }
        int current = p.Retry ? 3 : 2;
        bool marked = p.Poison
            ? await outbox.MarkPoisonedAsync(output, current, "terminal", "retained", token)
            : await outbox.MarkAsync(output, current, State.Dispatched, token);
        if (!marked) throw new InvalidDataException("Settlement");
        if (!p.TimerFirst) await Timer(due, true);
        await Timer(due + lease, false);
        await Claim(due + lease, 0);
        await Observe("terminal", 2, p.Poison ? State.Poisoned : State.Dispatched);
        return trace;
    }
}
