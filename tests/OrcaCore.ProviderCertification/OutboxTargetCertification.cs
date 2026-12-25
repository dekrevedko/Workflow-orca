using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed record OutboxFinding(string RecordKey, string Kind, int Attempt, string RawState, long Generation, string Finding);

/// <summary>One initialized store per provider class. Evidence is the raw retained form, never a port result.</summary>
public abstract class OutboxTargetStore : IAsyncLifetime
{
    private sealed class Operator : IDeadLetterAuthorization
    {
        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission, Guid? episodeId,
            CancellationToken token) => ValueTask.FromResult<DeadLetterAccess?>(new(store, "outbox-operator", permission,
                episodeId is { } id
                    ? new(id, OutboxTargetCertification.Destination, "ledger:verified", DateTimeOffset.UtcNow.AddHours(1), true, false, false)
                    : null));
    }

    private ServiceProvider? host;

    public IServiceProvider Host => host ?? throw new InvalidOperationException("The store is not open.");

    protected abstract IServiceCollection Services();

    /// <summary>Every retained outbox row, failure episode, repair receipt and audit entry.</summary>
    public abstract Task<string> EvidenceAsync(CancellationToken token);

    /// <summary>The same raw form of every outbox row except one.</summary>
    public abstract Task<string> OtherRowsAsync(Guid outboxRecordId, CancellationToken token);

    /// <summary>One retained outbox row in the same raw form.</summary>
    public abstract Task<string> RawAsync(Guid outboxRecordId, CancellationToken token);

    /// <summary>
    /// Writes a raw state past every provider rule, as an earlier version could have stored it. A value of 1 stands for
    /// an operator's reviewed repair to Dispatched.
    /// </summary>
    public abstract Task PlantAsync(Guid outboxRecordId, int state, CancellationToken token);

    /// <summary>The documented operator inventory for this provider.</summary>
    public abstract Task<IReadOnlyList<OutboxFinding>> InventoryAsync(CancellationToken token);

    /// <summary>The query printed in the operator guide, so the guide cannot drift from what is tested.</summary>
    protected static string DocumentedQuery(string heading)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "OrcaCore.slnx")))
            root = root.Parent ?? throw new DirectoryNotFoundException("The repository root was not found.");
        var section = File.ReadAllText(Path.Combine(root.FullName, "docs", "developers", "outbox-inventory.md")).ReplaceLineEndings("\n").Split("\n## ").Single(s => s.StartsWith(heading + "\n", StringComparison.Ordinal));
        return Assert.Single(section.Split("```sql\n").Skip(1)).Split("\n```")[0];
    }

    /// <summary>The provider's scan order for expired subscriptions.</summary>
    public virtual int ComparePruneOrder(Guid left, Guid right) => left.CompareTo(right);

    protected virtual Task StartAsync(CancellationToken token) => Task.CompletedTask;

    protected virtual ValueTask StopAsync() => ValueTask.CompletedTask;

    /// <summary>A new host over the same retained data.</summary>
    public ServiceProvider Open() => Services().AddSingleton<IDeadLetterAuthorization, Operator>().BuildServiceProvider();

    public virtual async ValueTask InitializeAsync()
    {
        var token = TestContext.Current.CancellationToken;
        await StartAsync(token);
        host = Open();
        await ((IWorkflowContractCatalog)host.GetRequiredService<IWorkflowEventStore>()).InitializeAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        if (host is not null) await host.DisposeAsync();
        await StopAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>
/// Expected results are written out per record shape and target. They never consult a production rule.
/// </summary>
[Trait("AC", "AC-712")]
public abstract partial class OutboxTargetCertification(OutboxTargetStore store)
{
    internal const string Destination = "billing.v1";
    private const string DagReady = "dag-run-ready-v1";
    private const string DagStart = "dag-child-start-v1";
    private const string Sibling = "invoice-sibling";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly string Writer = WorkerCapabilities.WriterKey("paid", 1, "wire");
    private static readonly HashSet<string> None = [];

    private IWorkflowEventStore Events => store.Host.GetRequiredService<IWorkflowEventStore>();
    private IWorkflowOutboxStore Outbox => store.Host.GetRequiredService<IWorkflowOutboxStore>();
    private IExternalDispatchGuard Guard => (IExternalDispatchGuard)Outbox;
    private IWorkflowDeadLetterStore DeadLetters => store.Host.GetRequiredService<IWorkflowDeadLetterStore>();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private WorkerCapabilities Scope(string? destination = Destination, string? writer = null, Guid? incarnation = null) =>
        new(incarnation ?? ((IWorkflowContractCatalog)Events).Incarnation, None, None, None,
            new HashSet<string> { writer ?? Writer }) { Destination = destination };

    private static OutboxWrite Publication(int limit) => new(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, "payment"u8.ToArray())
    {
        WorkerEnqueuedAt = DateTimeOffset.UtcNow, WorkerWriterKey = Writer, EventIdentity = Guid.NewGuid().ToString("N"),
        EventVersion = 1, ContentDigest = Convert.ToHexStringLower(SHA256.HashData("payment"u8)),
        Destination = Destination, FailureLimit = limit
    };

    private protected InstanceAuthorityClock Clock => ((IFencedTimerScheduler)Outbox).InstanceAuthorityClock;
    private protected Task<bool> ReleaseAsync(OutboxWrite row) => Outbox.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, Token);
    private protected Task<bool> EnterAsync(OutboxWrite row) => Guard.BeginSendAsync(row, Destination, Token);

    private async Task<OutboxWrite> SeedAsync(OutboxWrite row)
    {
        Assert.True((await Events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())), ExpectedVersion = StreamVersion.Empty,
            // The payload names its row, so a case can find its own sibling again.
            OutboxRecords = [row, new(OutboxRecordId.New(), Sibling, row.OutboxRecordId.Value.ToByteArray())]
        }, Token)).IsSuccess);
        return row;
    }

    // Another obligation of the same instance or run is still waiting and settles on its own handle.
    private async Task AssertSiblingProgressesAsync(OutboxWrite row)
    {
        var kind = row.Kind switch { DagReady => DagStart, DagStart => DagReady, _ => Sibling };
        var waiting = (await ClaimAsync(new(OutboxRecordId.New(), kind, [1]))).First(other => row.DagRunOwner is { } run
            ? other.DagRunOwner == run : other.Payload.AsSpan().SequenceEqual(row.OutboxRecordId.Value.ToByteArray()));
        Assert.Equal(1, waiting.DispatchAttempt);
        Assert.True(await MarkAsync(waiting, 1));
    }

    private Task<IReadOnlyList<OutboxWrite>> ClaimAsync(OutboxWrite row, TimeSpan? lease = null, WorkerCapabilities? scope = null) =>
        Outbox.ClaimAsync(new OutboxClaimRequest(1000, DateTimeOffset.UtcNow, lease ?? Lease)
        {
            KindSelector = OutboxKindSelector.Including(row.Kind),
            Capabilities = row.EventIdentity is null ? null : scope ?? Scope()
        }, Token);

    private protected async Task<OutboxWrite?> NextAsync(OutboxWrite row, TimeSpan? lease = null, WorkerCapabilities? scope = null) =>
        (await ClaimAsync(row, lease, scope)).SingleOrDefault(r => r.OutboxRecordId == row.OutboxRecordId);

    private protected async Task<OutboxWrite> ClaimedAsync(string shape, TimeSpan? lease = null, int limit = 5)
    {
        OutboxWrite row;
        if (shape is "dag-ready" or "dag-start")
        {
            var run = await DagRunCertification.SeedOutboxAsync(Events, Token);
            var kind = shape == "dag-ready" ? DagReady : DagStart;
            row = (await ClaimAsync(new(OutboxRecordId.New(), kind, [1]), lease)).First(r => r.DagRunOwner == run);
        }
        else
        {
            var seeded = await SeedAsync(shape switch
            {
                "custom" => new(OutboxRecordId.New(), "invoice-notice", [7]),
                "continuation" => new(OutboxRecordId.New(), OutboxKinds.Continue, [7]),
                "untyped" => new(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, [7]),
                "entered" or "waiting" => Publication(limit),
                _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null)
            });
            row = Assert.IsType<OutboxWrite>(await NextAsync(seeded, lease));
        }
        Assert.Equal(1, row.DispatchAttempt);
        if (shape == "entered") Assert.True(await EnterAsync(row));
        return row;
    }

    private protected Task<bool> MarkAsync(OutboxWrite row, int target, int? attempt = null) =>
        Outbox.MarkAsync(row.OutboxRecordId, attempt ?? row.DispatchAttempt, (OutboxRecordState)target, Token);

    private protected async Task<string> StateAsync(OutboxWrite row) =>
        (await Outbox.GetStateAsync(row.OutboxRecordId, Token)).Value.ToString();

    private protected async Task<DeadLetter[]> EpisodesAsync(OutboxWrite row)
    {
        var found = new List<DeadLetter>();
        string? cursor = null;
        do
        {
            var page = await DeadLetters.QueryAsync(new(100, cursor, DeadLetterDirection.Outbox), Token);
            found.AddRange(page.Items.Where(i => i.DeliveryId == $"o/{row.OutboxRecordId.Value:N}"));
            cursor = page.NextCursor;
        } while (cursor is not null);
        return [.. found];
    }

    public static TheoryData<string, int> RefusedTargets()
    {
        var cases = new TheoryData<string, int>();
        foreach (var shape in new[] { "custom", "continuation", "dag-ready", "dag-start", "untyped", "entered", "waiting" })
            foreach (var target in new[] { 0, 2, 5, 999, int.MaxValue, -1, int.MinValue }) cases.Add(shape, target);
        return cases;
    }

    // Pending = 0 and Claimed = 2 are stored states. The remaining values are undefined.
    [Theory]
    [MemberData(nameof(RefusedTargets))]
    public async Task RefusedTargetKeepsTheLiveAttempt(string shape, int target)
    {
        var row = await ClaimedAsync(shape);
        var before = await store.EvidenceAsync(Token);
        Assert.False(await MarkAsync(row, target));
        Assert.Equal(before, await store.EvidenceAsync(Token));
        Assert.Equal("Claimed", await StateAsync(row));
        Assert.Null(await NextAsync(row));

        // The same handle is still good for exactly one legal outcome.
        if (shape == "waiting") Assert.True(await EnterAsync(row));
        Assert.True(await MarkAsync(row, 1));
        Assert.Equal("Dispatched", await StateAsync(row));
        await AssertSpentAsync(row);
        await AssertSiblingProgressesAsync(row);
        Assert.Empty(await EpisodesAsync(row));
    }

    private protected async Task AssertSpentAsync(OutboxWrite row)
    {
        var settled = await store.EvidenceAsync(Token);
        foreach (var target in new[] { 1, 3, 4, 0, 2, 999 }) Assert.False(await MarkAsync(row, target));
        Assert.False(await ReleaseAsync(row));
        Assert.Equal(settled, await store.EvidenceAsync(Token));
    }

    [Theory]
    [InlineData("custom", 1, "Dispatched", 0)]
    [InlineData("custom", 3, "Retryable", 2)]
    [InlineData("custom", 4, "Poisoned", 0)]
    [InlineData("continuation", 1, "Dispatched", 0)]
    [InlineData("continuation", 3, "Retryable", 2)]
    [InlineData("continuation", 4, "Poisoned", 0)]
    [InlineData("dag-ready", 1, "Dispatched", 0)]
    [InlineData("dag-ready", 3, "Retryable", 2)]
    [InlineData("dag-ready", 4, "Poisoned", 0)]
    [InlineData("dag-start", 1, "Dispatched", 0)]
    [InlineData("dag-start", 3, "Retryable", 2)]
    [InlineData("dag-start", 4, "Poisoned", 0)]
    [InlineData("untyped", 1, "Dispatched", 0)]
    [InlineData("untyped", 3, "Retryable", 2)]
    [InlineData("untyped", 4, "Poisoned", 0)]
    [InlineData("entered", 1, "Dispatched", 0)]
    [InlineData("entered", 3, "Retryable", 0)]
    [InlineData("entered", 4, "Poisoned", 0)]
    public async Task PermittedTargetConsumesTheAttemptOnceWithoutAGrant(string shape, int target, string state, int nextAttempt)
    {
        Assert.Null(WorkerSettlement.Current);
        var row = await ClaimedAsync(shape);
        var others = await store.OtherRowsAsync(row.OutboxRecordId.Value, Token);
        // A publication waits one second before its first retry. Hold the provider clock so a slow host cannot reach it.
        var now = DateTimeOffset.UtcNow;
        OutboxWrite? next;
        try
        {
            Clock.TestUtcNow = () => now;
            Assert.True(await MarkAsync(row, target));
            Assert.Equal(state, await StateAsync(row));
            await AssertSpentAsync(row);
            Assert.Equal(others, await store.OtherRowsAsync(row.OutboxRecordId.Value, Token));
            next = await NextAsync(row);
        }
        finally { Clock.TestUtcNow = null; }
        Assert.Equal(nextAttempt, next?.DispatchAttempt ?? 0);
        var episodes = await EpisodesAsync(row);
        if (shape is "untyped" or "entered" && target == 4)
        {
            var episode = Assert.Single(episodes);
            Assert.Equal((1, 1), (episode.Failures, episode.Attempts));
        }
        else Assert.Empty(episodes);
        await AssertSiblingProgressesAsync(row);
        if (next is null) return;
        Assert.Equal(shape == "untyped" ? 1 : 0, next.FailureCount);
        Assert.Null(next.RetryNotBefore);
        // The superseded handle cannot touch the replacement claim.
        var replaced = await store.EvidenceAsync(Token);
        foreach (var requested in new[] { 1, 3, 4, 0, 2, 999 }) Assert.False(await MarkAsync(row, requested));
        Assert.Equal(replaced, await store.EvidenceAsync(Token));
        Assert.True(await MarkAsync(next, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task UnenteredPublicationRefusesEveryOrdinaryMark(int target)
    {
        var row = await ClaimedAsync("waiting");
        var before = await store.EvidenceAsync(Token);
        Assert.False(await MarkAsync(row, target));
        using (new WorkerSettlement(Scope())) Assert.False(await MarkAsync(row, target));
        Assert.Equal(before, await store.EvidenceAsync(Token));
        // Conditional release is not a failed dispatch and needs no entry proof.
        Assert.True(await ReleaseAsync(row));
        var next = Assert.IsType<OutboxWrite>(await NextAsync(row));
        Assert.Equal((2, 0, false), (next.DispatchAttempt, next.FailureCount, next.MayHaveSent));
        Assert.True(await EnterAsync(next));
        Assert.True(await MarkAsync(next, 1));
        Assert.Empty(await EpisodesAsync(row));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task FailureLimitRecordsOnePoisonDecision(int target)
    {
        var row = await ClaimedAsync("entered", limit: 1);
        Assert.True(await MarkAsync(row, target));
        Assert.Equal("Poisoned", await StateAsync(row));
        await AssertSpentAsync(row);
        var episode = Assert.Single(await EpisodesAsync(row));
        Assert.Equal((1, 1, true, 0L), (episode.Failures, episode.Attempts, episode.MayHaveSent, episode.Generation));
        Assert.Null(await NextAsync(row));
    }

    [Fact]
    public async Task RetryChargesOneFailureAndKeepsItsSchedule()
    {
        var row = await ClaimedAsync("entered");
        try
        {
            var failedAt = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            var now = failedAt;
            Clock.TestUtcNow = () => now;
            Assert.True(await MarkAsync(row, 3));
            now = failedAt.AddMilliseconds(999);
            Assert.Null(await NextAsync(row));
            now = failedAt.AddSeconds(1);
            var next = Assert.IsType<OutboxWrite>(await NextAsync(row));
            Assert.Equal((2, 1, true, 1), (next.DispatchAttempt, next.FailureCount, next.MayHaveSent, next.EnteredAttempt));
            Assert.Equal((failedAt, now), (next.LastFailureAt, next.RetryNotBefore));
            Assert.True(await ReleaseAsync(next));
        }
        finally { Clock.TestUtcNow = null; }
    }

    [Fact]
    public async Task MaterializationFailureNeedsAWorkerGrantAndKeepsDetail()
    {
        const string code = "workflow-event-materialization-failed";
        var row = await ClaimedAsync("waiting");
        var before = await store.EvidenceAsync(Token);
        Assert.False(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, code, "detail", Token));
        using (new WorkerSettlement(Scope()))
        {
            Assert.False(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, "other", "detail", Token));
            Assert.Equal(before, await store.EvidenceAsync(Token));
            Assert.True(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, code, "detail", Token));
        }
        Assert.Equal("Poisoned", await StateAsync(row));
        var episode = Assert.Single(await EpisodesAsync(row));
        Assert.Equal((code, 0, false), (episode.Reason, episode.Failures, episode.MayHaveSent));
        await AssertSpentAsync(row);
    }

    [Theory]
    [InlineData("custom", 0)]
    [InlineData("continuation", 0)]
    [InlineData("dag-start", 0)]
    [InlineData("untyped", 1)]
    [InlineData("entered", 1)]
    public async Task ExplicitPoisonDetailSurvivesLaterMarks(string shape, int episodes)
    {
        var row = await ClaimedAsync(shape);
        Assert.True(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, "sink-refused", "invoice 19", Token));
        await AssertSpentAsync(row);
        Assert.False(await Outbox.MarkPoisonedAsync(row.OutboxRecordId, row.DispatchAttempt, "other", "other", Token));
        var stored = (await Outbox.GetDispatchSnapshotAsync(row.OutboxRecordId, Token)).Value;
        Assert.Equal(("Poisoned", "sink-refused", "invoice 19"), (stored.State.ToString(), stored.PoisonCode, stored.PoisonDetail));
        var recorded = await EpisodesAsync(row);
        Assert.Equal(episodes, recorded.Length);
        Assert.All(recorded, e => Assert.Equal(("sink-refused", 1, 1), (e.Reason, e.Failures, e.Attempts)));
        Assert.Null(await NextAsync(row));
    }

    public static TheoryData<string, int> FencedTargets()
    {
        var cases = new TheoryData<string, int>();
        foreach (var shape in new[] { "custom", "continuation", "dag-ready", "dag-start", "untyped", "entered" })
            foreach (var target in new[] { 1, 999 }) cases.Add(shape, target);
        return cases;
    }

    [Theory]
    [MemberData(nameof(FencedTargets))]
    public async Task SuppliedIncarnationIsCheckedOnDirectSettlement(string shape, int target)
    {
        var row = await ClaimedAsync(shape);
        var before = await store.EvidenceAsync(Token);
        using (new WorkerSettlement(Scope(incarnation: Guid.NewGuid())))
            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MarkAsync(row, target));
        Assert.Equal(before, await store.EvidenceAsync(Token));
        // Generation zero needs neither a matching writer nor a matching destination.
        using (new WorkerSettlement(Scope("elsewhere", "another-writer"))) Assert.True(await MarkAsync(row, 1));
        await AssertSpentAsync(row);
    }

    [Theory]
    [MemberData(nameof(FencedTargets))]
    public async Task CanceledRequestChangesNothing(string shape, int target)
    {
        var row = await ClaimedAsync(shape);
        var before = await store.EvidenceAsync(Token);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Outbox.MarkAsync(row.OutboxRecordId,
            row.DispatchAttempt, (OutboxRecordState)target, canceled.Token));
        Assert.Equal(before, await store.EvidenceAsync(Token));
        Assert.True(await MarkAsync(row, 1));
    }

    [Theory]
    [MemberData(nameof(FencedTargets))]
    public async Task OnlyTheCurrentLiveAttemptSettles(string shape, int target)
    {
        var start = DateTimeOffset.UtcNow;
        var now = start;
        try
        {
            Clock.TestUtcNow = () => now;
            var row = await ClaimedAsync(shape, TimeSpan.FromSeconds(5));
            var before = await store.EvidenceAsync(Token);
            foreach (var attempt in new[] { 0, -1, 2 }) Assert.False(await MarkAsync(row, target, attempt));
            Assert.Equal(before, await store.EvidenceAsync(Token));

            now = start.AddSeconds(5);
            Assert.False(await MarkAsync(row, target));
            now = start.AddSeconds(1);
            foreach (var requested in new[] { 1, 3, 4, 999 }) Assert.False(await MarkAsync(row, requested));
            // Retirement survives the rollback, so a successor can claim before the original deadline.
            var next = Assert.IsType<OutboxWrite>(await NextAsync(row, TimeSpan.FromSeconds(5)));
            Assert.Equal((2, 0), (next.DispatchAttempt, next.FailureCount));
            Assert.Null(next.RetryNotBefore);
            var replaced = await store.EvidenceAsync(Token);
            Assert.False(await MarkAsync(row, target));
            Assert.Equal(replaced, await store.EvidenceAsync(Token));
            if (shape == "entered") Assert.True(await EnterAsync(next));
            Assert.True(await MarkAsync(next, 1));
            Assert.Empty(await EpisodesAsync(row));
        }
        finally { Clock.TestUtcNow = null; }
    }

    [Theory]
    [InlineData("absent", 1)]
    [InlineData("absent", 999)]
    [InlineData("writer", 1)]
    [InlineData("writer", 999)]
    [InlineData("destination", 1)]
    [InlineData("destination", 999)]
    [InlineData("incarnation", 1)]
    [InlineData("incarnation", 999)]
    [InlineData("earlier-attempt", 1)]
    [InlineData("earlier-attempt", 999)]
    [InlineData("matching", 0)]
    [InlineData("matching", 2)]
    [InlineData("matching", 999)]
    public async Task RedriveRequiresItsCurrentAttemptAndMatchingGrant(string defect, int target)
    {
        var first = await ClaimedAsync("entered", limit: 1);
        Assert.True(await MarkAsync(first, 3));
        var failed = Assert.Single(await EpisodesAsync(first));
        Assert.Equal(DeadLetterOutcome.Redriven, (await DeadLetters.RedriveAsync(new(Guid.NewGuid(), failed.Store, failed.Id,
            failed.DeliveryId, failed.Generation, failed.Revision, "Reconciled with the ledger"), Token)).Outcome);
        var row = Assert.IsType<OutboxWrite>(await NextAsync(first));
        Assert.Equal((1L, 2), (row.Generation, row.DispatchAttempt));
        var waiting = await store.EvidenceAsync(Token);
        // A matching grant does not replace proof that this attempt entered its destination.
        using (new WorkerSettlement(Scope()))
        {
            foreach (var requested in new[] { 1, 3, 4, 999 }) Assert.False(await MarkAsync(row, requested));
            Assert.Equal(waiting, await store.EvidenceAsync(Token));
            Assert.True(await EnterAsync(row));
        }
        var before = await store.EvidenceAsync(Token);

        var grant = defect switch
        {
            "absent" => null,
            "writer" => Scope(writer: "another-writer"),
            "destination" => Scope("elsewhere"),
            "incarnation" => Scope(incarnation: Guid.NewGuid()),
            _ => Scope()
        };
        using (new WorkerSettlement(grant))
        {
            if (defect == "incarnation")
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() => MarkAsync(row, target));
            else
                Assert.False(await MarkAsync(defect == "earlier-attempt" ? first : row, target));
        }
        Assert.Equal(before, await store.EvidenceAsync(Token));

        using (new WorkerSettlement(Scope()))
        {
            Assert.True(await MarkAsync(row, 1));
            await AssertSpentAsync(row);
        }
        Assert.Equal(DeadLetterStatus.Redriven, Assert.Single(await EpisodesAsync(first)).Status);
    }
}
