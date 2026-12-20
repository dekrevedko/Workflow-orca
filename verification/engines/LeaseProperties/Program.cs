using FsCheck.Fluent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.Verification;
using State = OrcaCore.Abstractions.Providers.OutboxRecordState;

var histories = Arb.From(
    from late in Gen.Elements(Op.ReleaseOld, Op.RetryOld, Op.DispatchOld)
    from tail in Gen.Sized(size => Gen.Elements(Enum.GetValues<Op>()).ArrayOf(size))
    select new History([Op.Claim, Op.Advance, Op.Claim, Op.Expire, Op.Claim, late, .. tail]),
    history => history.Steps.Select((_, i) =>
        new History([.. history.Steps[..i], .. history.Steps[(i + 1)..]])));
return TraceRunner.Run(args, "continuation lease", histories, CheckAsync,
    "Negative control substitutes the current attempt for a stale disposition.");

static async Task<string?> CheckAsync(History history, bool negativeControl)
{
    var clock = new ClaimClock();
    using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
        .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
    var events = services.GetRequiredService<IWorkflowEventStore>();
    var store = services.GetRequiredService<IWorkflowOutboxStore>();
    var stream = new WorkflowStreamId(InstanceId.Parse(Guid.CreateVersion7().ToString()));
    var id = OutboxRecordId.New();
    var epoch = DateTimeOffset.UnixEpoch;
    var token = CancellationToken.None;
    var append = await events.AppendAsync(new ProviderCommitBatch
    {
        StreamId = stream,
        ExpectedVersion = StreamVersion.Empty,
        Events = [new WorkflowStartedEvent
        {
            EventId = EventId.Create(Guid.CreateVersion7().ToString()),
            InstanceId = stream.InstanceId, CommandId = CommandId.New(), CausationId = CausationId.New(),
            DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial, OccurredAt = epoch
        }],
        OutboxRecords = [new OutboxWrite(id, OutboxKinds.Continue, [1])]
    }, token);
    if (!append.IsSuccess) return "Could not append initial continuation";

    int now = 0, deadline = 0, attempt = 0;
    var state = State.Pending;
    foreach (var op in history.Steps)
    {
        if (op == Op.Advance) clock.Seconds = ++now;
        else if (op == Op.Expire) clock.Seconds = now = Math.Max(now, deadline);
        else if (op == Op.Claim)
        {
            var available = state is State.Pending or State.Retryable || state == State.Claimed && now >= deadline;
            var rows = await store.ClaimAsync(new OutboxClaimRequest(1, epoch.AddSeconds(now), TimeSpan.FromSeconds(5)), token);
            if (rows.Count != (available ? 1 : 0)) return $"Unexpected claim count at {now}s";
            if (available)
            {
                attempt++;
                deadline = now + 5;
                state = State.Claimed;
                if (rows[0].OutboxRecordId != id || rows[0].DispatchAttempt != attempt)
                    return $"Expected attempt {attempt} on the original record";
            }
        }
        else
        {
            bool stale = op is Op.ReleaseOld or Op.RetryOld or Op.DispatchOld;
            if (attempt < (stale ? 2 : 1)) continue;
            int submitted = stale && !negativeControl ? attempt - 1 : attempt;
            var next = op is Op.Dispatch or Op.DispatchOld ? State.Dispatched : State.Retryable;
            var applied = op is Op.Release or Op.ReleaseOld
                ? await store.ReleaseAsync(id, submitted, token)
                : await store.MarkAsync(id, submitted, next, token);
            var expected = !stale && state == State.Claimed && now < deadline;
            if (applied != expected) return $"{op} on attempt {attempt} in {state} returned {applied}";
            if (expected) state = next;
        }
        var snapshot = await store.GetDispatchSnapshotAsync(id, token);
        if (!snapshot.HasValue || snapshot.Value.State != state) return $"Expected {state} after {op}";
    }
    return null;
}

internal sealed class ClaimClock : TimeProvider
{
    internal int Seconds { get; set; }
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddSeconds(Seconds);
}

internal enum Op { Claim, Advance, Expire, Release, Retry, Dispatch, ReleaseOld, RetryOld, DispatchOld }
internal sealed record History(Op[] Steps)
{
    public override string ToString() => string.Join(" -> ", Steps.AsEnumerable());
}
