using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using Xunit;
using Blocker = OrcaCore.Abstractions.Providers.WorkflowProviderMaintenanceBlocker;
using Disposition = OrcaCore.Abstractions.Providers.WorkflowProviderMaintenanceDisposition;

namespace OrcaCore.ProviderCertification;

/// <summary>
/// Rows written before invalid settlement targets were refused. Each fixture plants the raw state directly,
/// because no supported operation can produce it.
/// </summary>
[Trait("AC", "AC-712")]
public abstract class OutboxLegacyCertification(OutboxTargetStore store)
{
    private IWorkflowEventStore Events => store.Host.GetRequiredService<IWorkflowEventStore>();
    private IWorkflowOutboxStore Outbox => store.Host.GetRequiredService<IWorkflowOutboxStore>();
    private IWorkflowProviderMaintenanceStore Maintenance => store.Host.GetRequiredService<IWorkflowProviderMaintenanceStore>();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static OutboxWrite Row(string kind) => new(OutboxRecordId.New(), kind, "secret-payload"u8.ToArray());

    protected async Task<InstanceId> SeedAsync(WorkflowInstanceStatus status, params OutboxWrite[] rows)
    {
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var definition = DefinitionId.New();
        var at = DateTimeOffset.UtcNow;
        Assert.True((await Events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = rows,
            Events =
            [
                new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.CreateVersion7().ToString()), InstanceId = id, CommandId = CommandId.New(),
                    CausationId = CausationId.New(), OccurredAt = at, RootInstanceId = id, DefinitionId = definition,
                    DefinitionVersion = DefinitionVersion.Initial
                }
            ],
            ProjectionOperations = [Summary(id, definition, status)]
        }, Token)).IsSuccess);
        return id;
    }

    private static ProjectionWrite Summary(InstanceId id, DefinitionId definition, WorkflowInstanceStatus status) =>
        OperationalMaintenanceCertification.Projection(id, definition, DefinitionVersion.Initial, status, new StreamVersion(1));

    private async Task<Blocker?> InspectAsync(InstanceId id)
    {
        var found = await Maintenance.InspectForMaintenanceAsync(id, Token);
        Assert.True(found.Exists);
        return found.Blocker;
    }

    protected async Task AssertBlockedAsync(InstanceId id, Blocker blocker)
    {
        var before = await store.EvidenceAsync(Token);
        Assert.Equal(blocker, await InspectAsync(id));
        var request = new WorkflowProviderMaintenanceRequest(id, DateTimeOffset.UtcNow);
        var refused = new WorkflowProviderMaintenanceResult(Disposition.Rejected, blocker);
        Assert.Equal(refused, await Maintenance.ArchiveForMaintenanceAsync(request, Token));
        Assert.Equal(refused, await Maintenance.PurgeForMaintenanceAsync(request, Token));
        Assert.Equal(before, await store.EvidenceAsync(Token));
        Assert.Single(await Events.LoadTailAsync(new(id), StreamVersion.Empty, Token));
        Assert.Null((await Maintenance.InspectForMaintenanceAsync(id, Token)).ArchivedAt);
    }

    private async Task PurgeAsync(InstanceId id)
    {
        Assert.Null(await InspectAsync(id));
        var request = new WorkflowProviderMaintenanceRequest(id, DateTimeOffset.UtcNow);
        Assert.Equal(new(Disposition.Purged), await Maintenance.PurgeForMaintenanceAsync(request, Token));
        Assert.False((await Maintenance.InspectForMaintenanceAsync(id, Token)).Exists);
    }

    public static TheoryData<string, int> UnknownStates()
    {
        var cases = new TheoryData<string, int>();
        foreach (var kind in new[] { "invoice-notice", OutboxKinds.Continue, OutboxKinds.WorkflowEvent, "dag-run-ready-v1" })
            foreach (var state in new[] { 5, 999, -1 }) cases.Add(kind, state);
        return cases;
    }

    [Theory]
    [MemberData(nameof(UnknownStates))]
    public async Task UnknownStateStopsCleanupAfterACleanInspection(string kind, int state)
    {
        var suspect = Row(kind);
        var sibling = Row(kind);
        var id = await SeedAsync(WorkflowInstanceStatus.Completed, suspect, sibling);
        var unrelated = await SeedAsync(WorkflowInstanceStatus.Completed);
        foreach (var row in new[] { suspect, sibling }) await store.PlantAsync(row.OutboxRecordId.Value, 1, Token);
        Assert.Null(await InspectAsync(id));

        await store.PlantAsync(suspect.OutboxRecordId.Value, state, Token);
        await AssertBlockedAsync(id, Blocker.PendingOutboxDispatch);
        await PurgeAsync(unrelated);
        await AssertBlockedAsync(id, Blocker.PendingOutboxDispatch);

        // Cleanup resumes once an operator has reconciled the exact row.
        await store.PlantAsync(suspect.OutboxRecordId.Value, 1, Token);
        await PurgeAsync(id);
    }

    [Theory]
    [InlineData(WorkflowInstanceStatus.Running, 1, Blocker.ActiveInstance)]
    [InlineData(WorkflowInstanceStatus.Completed, 2, Blocker.ClaimedOutboxDispatch)]
    [InlineData(WorkflowInstanceStatus.Completed, 0, Blocker.PendingOutboxDispatch)]
    [InlineData(WorkflowInstanceStatus.Completed, 3, Blocker.PendingOutboxDispatch)]
    [InlineData(WorkflowInstanceStatus.Completed, 4, Blocker.PendingOutboxDispatch)]
    public async Task UnknownStateKeepsBlockerPrecedence(WorkflowInstanceStatus status, int sibling, Blocker expected)
    {
        var rows = new[] { Row("invoice-notice"), Row("invoice-notice") };
        var id = await SeedAsync(status, rows);
        await store.PlantAsync(rows[0].OutboxRecordId.Value, 999, Token);
        await store.PlantAsync(rows[1].OutboxRecordId.Value, sibling, Token);
        await AssertBlockedAsync(id, expected);
    }

    [Theory]
    [InlineData(0, Blocker.PendingOutboxDispatch)]
    [InlineData(1, null)]
    [InlineData(2, Blocker.ClaimedOutboxDispatch)]
    [InlineData(3, Blocker.PendingOutboxDispatch)]
    [InlineData(4, Blocker.PoisonedOutboxDispatch)]
    public async Task DefinedStatesKeepTheirBlocker(int state, Blocker? expected)
    {
        var row = Row("invoice-notice");
        var id = await SeedAsync(WorkflowInstanceStatus.Completed, row);
        await store.PlantAsync(row.OutboxRecordId.Value, state, Token);
        if (expected is { } blocker) await AssertBlockedAsync(id, blocker);
        else await PurgeAsync(id);
    }

    [Theory]
    [MemberData(nameof(UnknownStates))]
    public async Task UnknownRowStaysInertAfterReopen(string kind, int state)
    {
        var suspect = Row(kind);
        var healthy = Row(kind);
        await SeedAsync(WorkflowInstanceStatus.Completed, suspect);
        await SeedAsync(WorkflowInstanceStatus.Completed, healthy);
        await store.PlantAsync(suspect.OutboxRecordId.Value, state, Token);
        var raw = await store.RawAsync(suspect.OutboxRecordId.Value, Token);

        await using var reopened = store.Open();
        var outbox = reopened.GetRequiredService<IWorkflowOutboxStore>();
        await ((IWorkflowContractCatalog)outbox).InitializeAsync(Token);
        Assert.Equal(state, (int)(await outbox.GetStateAsync(suspect.OutboxRecordId, Token)).Value);
        var claimed = await outbox.ClaimAsync(new OutboxClaimRequest(1000, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5))
            { KindSelector = OutboxKindSelector.Including(kind) }, Token);
        Assert.DoesNotContain(claimed, row => row.OutboxRecordId == suspect.OutboxRecordId);
        var progress = Assert.Single(claimed, row => row.OutboxRecordId == healthy.OutboxRecordId);
        Assert.Equal(raw, await store.RawAsync(suspect.OutboxRecordId.Value, Token));
        Assert.True(await outbox.MarkAsync(progress.OutboxRecordId, progress.DispatchAttempt, OutboxRecordState.Dispatched, Token));
        await store.PlantAsync(suspect.OutboxRecordId.Value, 1, Token);
    }

    [Theory]
    [InlineData("invoice-notice")]
    [InlineData(OutboxKinds.Continue)]
    [InlineData(OutboxKinds.WorkflowEvent)]
    [InlineData("dag-run-ready-v1")]
    public async Task InventoryNamesOnlyUnrecognizedStates(string kind)
    {
        var rows = Enumerable.Range(0, 8).Select(_ => Row(kind)).ToArray();
        await SeedAsync(WorkflowInstanceStatus.Completed, rows);
        var states = new[] { 0, 1, 2, 3, 4, 5, 999, -1 };
        for (var i = 0; i < rows.Length; i++) await store.PlantAsync(rows[i].OutboxRecordId.Value, states[i], Token);
        var before = await store.EvidenceAsync(Token);
        var keys = rows.Select(r => r.OutboxRecordId.Value.ToString("D")).ToArray();
        var found = (await store.InventoryAsync(Token)).Where(f => keys.Contains(f.RecordKey)).OrderBy(f => Array.IndexOf(keys, f.RecordKey));
        Assert.Equal(new OutboxFinding[]
        {
            new(keys[5], kind, 0, "5", 0, "unknown-state"), new(keys[6], kind, 0, "999", 0, "unknown-state"),
            new(keys[7], kind, 0, "-1", 0, "unknown-state")
        }, found);
        Assert.Equal(before, await store.EvidenceAsync(Token));
    }

    [Theory]
    [InlineData(5, true)]
    [InlineData(999, true)]
    [InlineData(-1, true)]
    [InlineData(999, false)]
    public Task UnknownNoticeKeepsItsObserverGroup(int state, bool unsubscribe) =>
        DagRunCertification.UnknownNoticeKeepsGroupAsync(store, state, unsubscribe, Token);

    [Fact]
    public Task RetainedGroupsDoNotConsumeLiveCapacity() =>
        DagRunCertification.RetainedGroupsLeaveCapacityAsync(store, Token);

    [Fact]
    public Task BoundedPruningPassesRetainedGroupsAndResumes() =>
        DagRunCertification.PruningPassesRetainedGroupsAsync(store, Token);
}
