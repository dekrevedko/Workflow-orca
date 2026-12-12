using System.Text.Json;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    private abstract record CancellationCall;
    private sealed record AcquireCancellation(DagRunLeaseRequestV1 Request) : CancellationCall;
    private sealed record ReleaseCancellation(DagRunFenceV1 Fence) : CancellationCall;
    private sealed record AppendCancellation(ProviderCommitBatch Batch, int Intent) : CancellationCall;
    private sealed record ReadCancellation : CancellationCall;
    private sealed record PublishCancellationFault(ProviderCommitBatch Batch) : CancellationCall;

    private sealed record CancellationReply(string Code, long Version = 0, DagRunFenceV1? Fence = null,
        DagRunStateV1? Phase = null, DagNodeStateV1? First = null, DagNodeStateV1? Second = null);

    private sealed record CancellationObservation(CancellationCall Call, long Invocation, long Response,
        CancellationReply Reply);

    private sealed record CancellationModel(long Version, long Token, DagRunFenceV1? Active = null,
        bool Spent = false, Guid? Winner = null, int? Intent = null, long ReceiptVersion = 0, bool Faulted = false);

    // The prefix admits node zero and releases its turn. The explored suffix has a fixed graph and
    // a frozen lease clock, two independent cancellation contenders, and one successor owner.
    public static async Task ConcurrentCancellationLinearizesAsync(IWorkflowEventStore store, bool reverse,
        Func<(Task Entered, Action Release)> holdNextClockRead, CancellationToken token)
    {
        var initial = Initial();
        var stream = WorkflowStreamId.ForDagRun(initial.RunId);
        Assert.True((await store.AppendAsync(Creation(initial), token)).IsSuccess);
        var admission = await store.AcquireDagRunLeaseAsync(Request(initial.RunId), token);
        Assert.Equal(DagRunLeaseOutcomeV1.Granted, admission.Outcome);
        var admitted = Admit(initial, admission.Fence!);
        Assert.True((await store.AppendAsync(admitted, token)).IsSuccess);
        Assert.Equal(DagRunLeaseOutcomeV1.Released,
            (await store.ReleaseDagRunLeaseAsync(admission.Fence!, token)).Outcome);
        var running = Snapshot(admitted);

        var history = new List<CancellationObservation>();
        long clock = 0;

        async Task<CancellationObservation> Observe(CancellationCall call, TaskCompletionSource? entering = null)
        {
            var invocation = Interlocked.Increment(ref clock);
            entering?.SetResult();
            var result = await InvokeCancellationAsync(store, stream, call, token);
            return new(call, invocation, Interlocked.Increment(ref clock), result);
        }

        async Task<CancellationReply> ObserveInOrder(CancellationCall call)
        {
            var observation = await Observe(call);
            history.Add(observation);
            return observation.Reply;
        }

        async Task<CancellationObservation[]> Race(CancellationCall first, params CancellationCall[] others)
        {
            var (entered, release) = holdNextClockRead();
            Task<CancellationObservation> Start(CancellationCall call, TaskCompletionSource? entering = null) =>
                Task.Factory.StartNew(() => Observe(call, entering), CancellationToken.None,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

            var held = Start(first);
            var contenders = new List<Task<CancellationObservation>> { held };
            try
            {
                await entered.WaitAsync(token);
                var entering = others.Select(_ => new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
                contenders.AddRange(others.Select((call, i) => Start(call, entering[i])));
                await Task.WhenAll(entering.Select(signal => signal.Task)).WaitAsync(token);
            }
            finally
            {
                release();
            }

            var result = await Task.WhenAll(contenders);
            Assert.All(result.Skip(1), other => Assert.True(
                result[0].Invocation < other.Response && other.Invocation < result[0].Response,
                "Contender and held provider call must overlap."));
            history.AddRange(result);
            return result;
        }

        var before = await ObserveInOrder(new ReadCancellation());
        var firstRequest = Request(initial.RunId) with { Purpose = DagRunLeasePurposeV1.RunCancellation };
        var owner = await ObserveInOrder(new AcquireCancellation(firstRequest));
        Assert.Equal("Granted", owner.Code);
        var first = new AppendCancellation(CancellationBatch(running, owner.Fence!, Guid.NewGuid()), 0);
        var second = new AppendCancellation(CancellationBatch(running, owner.Fence!, Guid.NewGuid()), 0);
        var contested = await Race(reverse ? second : first, reverse ? first : second, new ReadCancellation());
        var commit = Assert.Single(contested, observation => observation.Reply.Code == "Committed");
        var lost = Assert.Single(contested, observation => observation.Reply.Code == "DAG_VERSION_CONFLICT");
        var winner = Assert.IsType<AppendCancellation>(commit.Call);
        var cancelled = Snapshot(winner.Batch);
        var spent = new AppendCancellation(CancellationBatch(cancelled, owner.Fence!, Guid.NewGuid()), 1);
        Assert.Equal("DAG_TURN_ALREADY_COMMITTED", (await ObserveInOrder(spent)).Code);
        await ObserveInOrder(new ReleaseCancellation(owner.Fence!));

        // Advance the head so an exact retry has to return its stored receipt version.
        var inspection = await ObserveInOrder(new AcquireCancellation(Request(initial.RunId) with
            { Purpose = DagRunLeasePurposeV1.IntegrityReconciliation }));
        Assert.Equal("Granted", inspection.Code);
        var fault = new DagRunRecordV1(1, DagRunRecordKindV1.IntegrityFaulted, initial.RunId, Guid.NewGuid(),
            cancelled.StreamVersion.Next(), DagRunStateV1.IntegrityFault, null, [], cancelled.UpdatedAt, null);
        var faulted = cancelled with { State = fault.State, StreamVersion = fault.StreamVersion };
        var faultReply = await ObserveInOrder(new PublishCancellationFault(Batch(faulted, [fault], inspection.Fence!, [])));
        Assert.Equal("Committed", faultReply.Code);
        await ObserveInOrder(new ReleaseCancellation(inspection.Fence!));

        var nextRequest = Request(initial.RunId) with { Purpose = DagRunLeasePurposeV1.RunCancellation };
        var successor = await ObserveInOrder(new AcquireCancellation(nextRequest));
        Assert.Equal("Granted", successor.Code);

        var conflict = new AppendCancellation(
            CancellationBatch(faulted, successor.Fence!, winner.Batch.DagRun!.OperationId), 1);
        var stale = new AppendCancellation(CancellationBatch(faulted, owner.Fence!, Guid.NewGuid()), 1);
        var fresh = new AppendCancellation(CancellationBatch(faulted, successor.Fence!, Guid.NewGuid()), 1);

        var retries = await Race(winner, conflict, stale, fresh, new ReadCancellation());
        Assert.Equal("Committed", retries[0].Reply.Code);
        Assert.Equal(commit.Reply.Version, retries[0].Reply.Version);
        Assert.Equal("DAG_INTEGRITY_CONFLICT", retries[1].Reply.Code);
        Assert.Equal("DAG_STALE_FENCE", retries[2].Reply.Code);
        Assert.Equal("DAG_PROTOCOL_INVALID", retries[3].Reply.Code);
        await ObserveInOrder(new ReleaseCancellation(successor.Fence!));
        var post = await ObserveInOrder(new ReadCancellation());

        var model = new CancellationModel(2, 1);
        Assert.True(CancellationHistoryLinearizes(model, history), FormatCancellationHistory(history));

        // Feed the same checker impossible value observations, including a read whose real-time
        // order prevents moving it before the committed barrier.
        Assert.False(CancellationHistoryLinearizes(model, Replace(lost, commit.Reply)));
        Assert.False(CancellationHistoryLinearizes(model, Replace(retries[0], retries[0].Reply with
            { Version = faultReply.Version })));
        Assert.False(CancellationHistoryLinearizes(model, Replace(history[^1], before)));
        Assert.Equal(faulted.StreamVersion.Value, post.Version);
        var tail = await store.LoadDagRunTailAsync(stream, initial.StreamVersion, token);
        Assert.Collection(tail,
            record => Assert.Equal(DagRunRecordKindV1.InputAdmitted, record.Kind),
            record =>
            {
                Assert.Equal(DagRunRecordKindV1.CancellationRequested, record.Kind);
                Assert.Equal(winner.Batch.DagRun!.OperationId, record.OperationId);
                Assert.Equal(commit.Reply.Version, record.StreamVersion.Value);
            },
            record =>
            {
                Assert.Equal(DagRunRecordKindV1.IntegrityFaulted, record.Kind);
                Assert.Equal(faultReply.Version, record.StreamVersion.Value);
            });

        CancellationObservation[] Replace(CancellationObservation target, CancellationReply replacement) =>
            history.Select(entry => entry == target ? entry with { Reply = replacement } : entry).ToArray();
    }

    private static ProviderCommitBatch CancellationBatch(DagRunSnapshotV1 before, DagRunFenceV1 fence, Guid operation)
    {
        var time = before.UpdatedAt.AddTicks(1);
        var fresh = before.State == DagRunStateV1.Running;
        var nodes = fresh
            ? new[] { before.Nodes[0] with { State = DagNodeStateV1.CancellationRequested },
                before.Nodes[1] with { State = DagNodeStateV1.Cancelled, CompletedAt = time } }
            : before.Nodes.ToArray();
        DagRunNodeChangeV1[] changes = fresh ? nodes.Select(node => new DagRunNodeChangeV1(node.Ordinal,
            node.State, node.ChildInstanceId, null, null, null, node.ReadyAt, node.StartedAt, node.CompletedAt))
            .ToArray() : [];
        var fact = new DagRunRecordV1(1, DagRunRecordKindV1.CancellationRequested, before.RunId, operation,
            before.StreamVersion.Next(), DagRunStateV1.CancellationRequested, null, changes, time, null);
        return Batch(before with { State = fact.State, StreamVersion = fact.StreamVersion, UpdatedAt = time,
            Nodes = nodes }, [fact], fence, []);
    }

    private static async Task<CancellationReply> InvokeCancellationAsync(IWorkflowEventStore store,
        WorkflowStreamId stream, CancellationCall call, CancellationToken token)
    {
        switch (call)
        {
            case AcquireCancellation acquire:
                return LeaseReply(await store.AcquireDagRunLeaseAsync(acquire.Request, token));
            case ReleaseCancellation release:
                return LeaseReply(await store.ReleaseDagRunLeaseAsync(release.Fence, token));
            case AppendCancellation append:
                return await AppendReply(append.Batch);
            case PublishCancellationFault fault:
                return await AppendReply(fault.Batch);
            case ReadCancellation:
                var checkpoint = (await store.LoadDagRunCheckpointAsync(stream, token)).Value;
                using (var json = JsonDocument.Parse(checkpoint.Payload))
                {
                    var snapshot = json.RootElement.GetProperty("snapshot").Deserialize<DagRunSnapshotV1>(Json)!;
                    Assert.Equal(checkpoint.StreamVersion, snapshot.StreamVersion);
                    return new("Read", checkpoint.StreamVersion.Value, Phase: snapshot.State,
                        First: snapshot.Nodes[0].State, Second: snapshot.Nodes[1].State);
                }
            default:
                throw new InvalidOperationException($"Unhandled call {call.GetType().Name}.");
        }

        async Task<CancellationReply> AppendReply(ProviderCommitBatch batch)
        {
            var result = await store.AppendAsync(batch, token);
            return result.IsSuccess ? new("Committed", result.Value.NewVersion.Value) :
                new(result.Error.Message.Split(':', 2)[0]);
        }

        static CancellationReply LeaseReply(DagRunLeaseResultV1 lease) =>
            new(lease.Outcome.ToString(), lease.CurrentVersion?.Value ?? 0, lease.Fence);
    }

    private static bool CancellationHistoryLinearizes(CancellationModel start,
        IReadOnlyList<CancellationObservation> history)
    {
        if (history.Count >= 64) throw new ArgumentOutOfRangeException(nameof(history));
        var predecessors = new ulong[history.Count];
        for (var i = 0; i < history.Count; i++)
            for (var j = 0; j < history.Count; j++)
                if (history[j].Response < history[i].Invocation)
                    predecessors[i] |= 1UL << j;

        var complete = (1UL << history.Count) - 1;
        return Search(start, 0);

        bool Search(CancellationModel state, ulong selected)
        {
            if (selected == complete) return true;
            for (var i = 0; i < history.Count; i++)
            {
                var bit = 1UL << i;
                if ((selected & bit) != 0 || (predecessors[i] & ~selected) != 0) continue;
                var (next, response) = ApplyCancellation(state, history[i].Call);
                if (response == history[i].Reply && Search(next, selected | bit)) return true;
            }
            return false;
        }
    }

    private static (CancellationModel State, CancellationReply Reply) ApplyCancellation(CancellationModel state,
        CancellationCall call)
    {
        switch (call)
        {
            case AcquireCancellation(var request) when state.Active is null:
                var grant = new DagRunFenceV1(request.RunId, request.OwnerId, state.Token + 1, request.RequestId);
                return (state with { Active = grant, Token = grant.Token, Spent = false },
                    new("Granted", state.Version, grant));
            case ReleaseCancellation(var fence) when fence == state.Active:
                return (state with { Active = null }, new("Released", state.Version, fence));
            case ReadCancellation:
                return (state, state.Winner is null
                    ? new("Read", state.Version, Phase: DagRunStateV1.Running,
                        First: DagNodeStateV1.StartAuthorized, Second: DagNodeStateV1.Ready)
                    : new("Read", state.Version, Phase: state.Faulted ? DagRunStateV1.IntegrityFault :
                        DagRunStateV1.CancellationRequested,
                        First: DagNodeStateV1.CancellationRequested, Second: DagNodeStateV1.Cancelled));
            case PublishCancellationFault(var fault) when state.Winner is not null && !state.Faulted &&
                !state.Spent && state.Active == fault.DagRun!.Fence && state.Version == fault.ExpectedVersion.Value:
                return (state with { Version = state.Version + 1, Faulted = true, Spent = true },
                    new("Committed", state.Version + 1));
            case AppendCancellation(var batch, var intent):
                var operation = batch.DagRun!;
                if (operation.OperationId == state.Winner)
                    return (state, intent == state.Intent ? new("Committed", state.ReceiptVersion) :
                        new("DAG_INTEGRITY_CONFLICT"));
                if (batch.ExpectedVersion.Value != state.Version) return (state, new("DAG_VERSION_CONFLICT"));
                if (operation.Fence != state.Active) return (state, new("DAG_STALE_FENCE"));
                if (state.Spent) return (state, new("DAG_TURN_ALREADY_COMMITTED"));
                if (state.Winner is not null) return (state, new("DAG_PROTOCOL_INVALID"));

                var nextVersion = state.Version + 1;
                return (state with { Version = nextVersion, Spent = true, Winner = operation.OperationId,
                    Intent = intent, ReceiptVersion = nextVersion }, new("Committed", nextVersion));
            default:
                // The fixture schedules only releases of the current owner and grants on a free turn.
                return (state, new("OutsideModel"));
        }
    }

    private static string FormatCancellationHistory(IEnumerable<CancellationObservation> history) =>
        string.Join(Environment.NewLine, history.OrderBy(entry => entry.Invocation).Select(entry =>
        {
            var description = entry.Call switch
            {
                AppendCancellation(var batch, var intent) =>
                    $"append {batch.DagRun!.OperationId} intent={intent} token={batch.DagRun.Fence?.Token} expected={batch.ExpectedVersion.Value}",
                AcquireCancellation(var request) => $"acquire {request.RequestId}",
                ReleaseCancellation(var fence) => $"release {fence.Token}",
                PublishCancellationFault(var batch) => $"publish fault at {batch.ExpectedVersion.Value}",
                _ => "read"
            };
            return $"[{entry.Invocation},{entry.Response}] {description} => {entry.Reply}";
        }));
}

public sealed class DagLinearizabilityClock(CancellationToken token) : TimeProvider
{
    private readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    private Action? hold;

    public override DateTimeOffset GetUtcNow()
    {
        Interlocked.Exchange(ref hold, null)?.Invoke();
        return now;
    }

    public (Task Entered, Action Release) HoldNext()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Pause()
        {
            entered.SetResult();
            release.Task.Wait(token);
        }

        if (Interlocked.CompareExchange(ref hold, Pause, null) is not null)
            throw new InvalidOperationException("The previous provider clock hold is still armed.");
        return (entered.Task, release.SetResult);
    }
}
