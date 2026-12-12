using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Providers.InMemory;
using static Orca.Verification.Stateful.DagFixture;

namespace Orca.Verification.Stateful;

internal enum ActionKind { Acquire, Poll, Renew, Release, Advance, Write, StaleWrite, WrongVersion, Replay, CancelWait }
internal readonly record struct Command(ActionKind Kind, int Actor, int Argument)
{
    public override string ToString() => $"{Kind}({Actor},{Argument})";
}

internal sealed record History(Command[] Commands)
{
    public override string ToString() => string.Join(" ", Commands);
}

internal sealed class ScenarioClock : TimeProvider
{
    internal int Seconds { get; set; }

    public override DateTimeOffset GetUtcNow() => Epoch.AddSeconds(Seconds);
}

internal sealed class HistoryCheck(
    IWorkflowEventStore store, IWorkflowOutboxStore outbox, ScenarioClock clock, bool negativeControl,
    Dictionary<string, int> coverage)
{
    private sealed class Ticket(int owner, int id, int rank, int waitUntil)
    {
        internal int Owner { get; } = owner;
        internal int Id { get; } = id;
        internal int Rank { get; } = rank;
        internal int WaitUntil { get; set; } = waitUntil;
        internal int Expires { get; set; }
        internal int Limit { get; set; }
        internal long Token { get; set; }
        internal bool Consumed { get; set; }
        internal bool Wrote { get; set; }
        internal DagRunFenceV1 Fence => new(RunId, DagFixture.Id(5, Owner), Token, DagFixture.Id(6, Id));
    }

    private readonly List<Ticket> tickets = [];
    private readonly List<(ProviderCommitBatch Batch, Ticket Ticket, int Version)> writes = [];
    private DagRunSnapshotV1 snapshot = Initial();
    private Ticket? active;
    private long nextToken;
    private int Head => writes.Count + 1;
    private int Now => clock.Seconds;
    private bool Live(Ticket? ticket) => ticket is not null && ticket == active &&
        !ticket.Consumed && ticket.Expires > Now;

    internal static async Task Run(History history, bool negativeControl, Dictionary<string, int> coverage)
    {
        var clock = new ScenarioClock();
        var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
            .AddOrcaCoreInMemoryDurableProvider();
        await using var provider = services.BuildServiceProvider();
        var store = provider.GetRequiredService<IWorkflowEventStore>();
        var check = new HistoryCheck(store, provider.GetRequiredService<IWorkflowOutboxStore>(), clock,
            negativeControl, coverage);
        var created = await store.AppendAsync(Creation(check.snapshot), default);
        Equal("creation result", 1L, created.IsSuccess ? created.Value.NewVersion.Value : -1L);
        for (var i = 0; i < history.Commands.Length; i++)
        {
            try
            {
                await check.Apply(history.Commands[i], i + 1);
                await check.Observe();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"step {i + 1} {history.Commands[i]}: {ex.Message}", ex);
            }
        }
    }

    private async Task Apply(Command command, int index)
    {
        var last = tickets.LastOrDefault(t => t.Owner == command.Actor);
        var ticket = command.Argument % 2 == 0 ? active ?? last : last;
        var fence = ticket is { Token: > 0 } ? ticket.Fence
            : new DagRunFenceV1(RunId, Id(5, command.Actor), 1, Id(6, 0));
        switch (command.Kind)
        {
            case ActionKind.Acquire:
                await Acquire(command.Actor, index);
                break;
            case ActionKind.Poll:
                await Acquire(command.Actor, last?.Id ?? index);
                break;
            case ActionKind.Renew:
                await Renew(ticket, fence);
                break;
            case ActionKind.Release:
                await Release(ticket, fence);
                break;
            case ActionKind.CancelWait:
                await store.CancelDagRunLeaseRequestAsync(RunId, Id(5, command.Actor), Id(6, last?.Id ?? 0), default);
                if (last is { Consumed: false, Token: 0 })
                {
                    last.Consumed = true;
                    Cover("cancelled waiter");
                }
                break;
            case ActionKind.Advance:
                var wasLive = Live(active);
                clock.Seconds += command.Argument;
                if (wasLive && !Live(active))
                    Cover("expired turn");
                break;
            case ActionKind.Replay:
                if (writes.Count > 0)
                    await Replay(writes[command.Argument % writes.Count]);
                break;
            default:
                await Write(command.Kind, fence, index);
                break;
        }
    }

    private async Task Acquire(int owner, int id)
    {
        foreach (var candidate in tickets.Where(t => !t.Consumed))
        {
            var deadline = candidate.Token > 0 ? candidate.Expires : candidate.WaitUntil;
            if (deadline > Now)
                continue;
            candidate.Consumed = true;
            if (active == candidate)
                active = null;
        }

        var row = tickets.Find(t => t.Id == id);
        var actual = await store.AcquireDagRunLeaseAsync(Request(owner, id), default);
        if (row is { Consumed: true })
        {
            CheckLease(actual, DagRunLeaseOutcomeV1.StaleFence);
            Cover("consumed request");
            return;
        }
        if (row is null && tickets.Exists(t => t.Owner == owner && !t.Consumed))
        {
            CheckLease(actual, DagRunLeaseOutcomeV1.OwnerBusy);
            Cover("owner busy");
            return;
        }
        if (row is null)
        {
            row = new(owner, id, tickets.Count + 1, Now + 30);
            tickets.Add(row);
        }
        if (row != active)
        {
            row.WaitUntil = Now + 30;
            var first = tickets.Find(t => !t.Consumed && t.Token == 0);
            if (active is null && first == row)
            {
                active = row;
                row.Token = ++nextToken;
                row.Expires = Now + 5;
                row.Limit = Now + 15;
                Cover("granted turn");
            }
            else
            {
                CheckLease(actual, DagRunLeaseOutcomeV1.Queued, row.Rank);
                Cover(active is null ? "FIFO head respected" : "queued behind active turn");
                return;
            }
        }
        CheckLease(actual, DagRunLeaseOutcomeV1.Granted, row.Rank, row.Fence, row.Expires, row.Limit);
    }

    private async Task Renew(Ticket? ticket, DagRunFenceV1 fence)
    {
        var request = new DagRunLeaseRequestV1(RunId, fence.OwnerId, fence.RequestId,
            DagRunLeasePurposeV1.Admission, fence.Token, TimeSpan.FromSeconds(5));
        var result = await store.RenewDagRunLeaseAsync(request, default);
        if (ticket is null || !Live(ticket))
        {
            CheckLease(result, DagRunLeaseOutcomeV1.StaleFence);
            Cover("stale renewal");
            return;
        }
        ticket.Expires = Math.Min(ticket.Limit, Now + 5);
        CheckLease(result, DagRunLeaseOutcomeV1.Granted, ticket.Rank, ticket.Fence, ticket.Expires, ticket.Limit);
        Cover("renewed turn");
    }

    private async Task Release(Ticket? ticket, DagRunFenceV1 fence)
    {
        var result = await store.ReleaseDagRunLeaseAsync(fence, default);
        if (ticket is not { Token: > 0 })
        {
            CheckLease(result, DagRunLeaseOutcomeV1.StaleFence);
            Cover("unknown release");
            return;
        }
        if (active == ticket)
            active = null;
        else if (Live(active))
            Cover("old release during new turn");
        ticket.Consumed = true;
        CheckLease(result, DagRunLeaseOutcomeV1.Released, ticket.Rank, ticket.Fence);
        Cover("released turn");
    }

    private async Task Write(ActionKind kind, DagRunFenceV1 fence, int operation)
    {
        if (writes.Count == NodeCount)
            return;

        if (kind == ActionKind.StaleWrite)
            fence = fence with { Token = fence.Token + 1 };

        var (batch, after) = Admit(snapshot, fence, writes.Count, operation);
        if (kind == ActionKind.WrongVersion)
            batch = batch with { ExpectedVersion = new StreamVersion(Head + 1) };
        var result = await store.AppendAsync(batch, default);
        var acceptedFence = Live(active) && active!.Fence == fence;
        var expected = kind == ActionKind.WrongVersion ? "DAG_VERSION_CONFLICT"
            : !acceptedFence ? "DAG_STALE_FENCE"
            : active!.Wrote ? "DAG_TURN_ALREADY_COMMITTED"
            : null;
        if (expected is not null)
        {
            CheckError(result, expected);
            Equal("rejected admission outbox absent", false,
                (await outbox.GetStateAsync(OutboxId(operation), default)).HasValue);
            Cover(expected);
            return;
        }

        Equal("new admission result version", (long)Head + 1,
            result.IsSuccess ? result.Value.NewVersion.Value : -1L);
        snapshot = after;
        active!.Wrote = true;
        writes.Add((batch, active, Head + 1));
        Equal("committed admission outbox present", true,
            (await outbox.GetStateAsync(OutboxId(operation), default)).HasValue);
        Cover("committed admission");
    }

    private async Task Replay((ProviderCommitBatch Batch, Ticket Ticket, int Version) receipt)
    {
        var result = await store.AppendAsync(receipt.Batch, default);
        var observed = result.IsSuccess ? result.Value.NewVersion.Value.ToString() : result.Error.Message;
        var inactiveFence = !Live(receipt.Ticket);
        if (inactiveFence)
        {
            Cover("replayed after fence loss");
            // Mutate the observed response before the usual oracle, leaving the provider and model intact.
            if (negativeControl && result.IsSuccess)
                observed = "DAG_STALE_FENCE (negative control)";
        }
        Equal("receipt result version", receipt.Version.ToString(), observed);
        Cover("exact replay");
    }

    private async Task Observe()
    {
        var checkpoint = await store.LoadDagRunCheckpointAsync(DagFixture.Stream, default);
        Equal("checkpoint head", (long)Head, checkpoint.Value.StreamVersion.Value);
        var saved = OrcaCore.Abstractions.Providers.Dag.Internal.DagRunStoreRules.ReadCheckpoint(checkpoint.Value);
        Equal("checkpoint states", string.Join(",", snapshot.Nodes.Select(n => n.State)),
            string.Join(",", saved.Nodes.Select(n => n.State)));
        var tail = await store.LoadDagRunTailAsync(DagFixture.Stream, default, default);
        Equal("contiguous stream versions", string.Join(",", Enumerable.Range(1, Head)),
            string.Join(",", tail.Select(r => r.StreamVersion.Value)));
        Equal("committed operation identities", string.Join(",", writes.Select(w => w.Batch.DagRun!.OperationId)),
            string.Join(",", tail.Skip(1).Select(r => r.OperationId)));
    }

    private static DagRunLeaseRequestV1 Request(int owner, int id) =>
        new(RunId, Id(5, owner), Id(6, id), DagRunLeasePurposeV1.Admission, null, TimeSpan.FromSeconds(5));

    private void CheckLease(DagRunLeaseResultV1 actual, DagRunLeaseOutcomeV1 outcome, long? rank = null,
        DagRunFenceV1? fence = null, int? expires = null, int? limit = null) =>
        Equal("lease result", new DagRunLeaseResultV1(outcome, fence,
            expires.HasValue ? Epoch.AddSeconds(expires.Value) : null,
            limit.HasValue ? Epoch.AddSeconds(limit.Value) : null, rank, new StreamVersion(Head)), actual);

    private static void CheckError(Result<AppendEventsResult> result, string code) =>
        Equal("append result", code, result.IsFailure ? result.Error.Message.Split(':', 2)[0] : "success");

    private void Cover(string label) => coverage[label] = coverage.GetValueOrDefault(label) + 1;

    private static void Equal<T>(string label, T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"{label}: expected {expected}; observed {actual}");
    }
}
