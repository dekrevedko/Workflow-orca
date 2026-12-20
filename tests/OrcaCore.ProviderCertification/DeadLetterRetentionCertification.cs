using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryDeadLetterRetentionTests
{
    [Fact]
    [Trait("AC", "AC-670")]
    public Task PurgeRace() => DeadLetterRetentionCertification.VerifyAsync(
        () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider(), false);
}

public static class DeadLetterRetentionCertification
{
    private sealed class Operator : IDeadLetterAuthorization
    {
        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission, Guid? episodeId,
            CancellationToken token) => ValueTask.FromResult<DeadLetterAccess?>(new(store, "retention-test", permission,
                episodeId is { } id ? new(id, "billing", "verified", DateTimeOffset.UtcNow.AddHours(1), true, false, false) : null));
    }

    public static async Task VerifyAsync(Func<IServiceCollection> open, bool durable)
    {
        var token = TestContext.Current.CancellationToken;
        ServiceProvider Build() => open().AddSingleton<IDeadLetterAuthorization, Operator>().BuildServiceProvider();
        await using var first = Build();
        await using var second = durable ? Build() : null;
        var events = first.GetRequiredService<IWorkflowEventStore>();
        var catalog = (IWorkflowContractCatalog)events;
        await catalog.InitializeAsync(token);
        var admin = first.GetRequiredService<IWorkflowDeadLetterStore>();
        var maintenance = (second ?? first).GetRequiredService<IWorkflowProviderMaintenanceStore>();
        var outbox = first.GetRequiredService<IWorkflowOutboxStore>();
        var guard = (IExternalDispatchGuard)outbox;
        var now = DateTimeOffset.UtcNow;
        var producer = InstanceId.Parse(Guid.NewGuid().ToString());
        var definition = DefinitionId.New();
        var key = WorkerCapabilities.WriterKey("paid", 1, "wire");
        var empty = new HashSet<string>();
        var scope = new WorkerCapabilities(catalog.Incarnation, empty, empty, empty, new HashSet<string> { key })
            { Destination = "billing" };
        var payload = "payment"u8.ToArray();
        var publication = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.WorkflowEvent, payload)
        {
            WorkerEnqueuedAt = now, WorkerWriterKey = key, EventIdentity = "payment", EventVersion = 1,
            ContentDigest = Convert.ToHexStringLower(SHA256.HashData(payload)), Destination = "billing", FailureLimit = 1
        };
        var batch = new ProviderCommitBatch
        {
            StreamId = new(producer), ExpectedVersion = StreamVersion.Empty,
            Events = [new WorkflowStartedEvent
            {
                EventId = EventId.Create("start"), CommandId = CommandId.New(), CausationId = CausationId.New(),
                OccurredAt = now, DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial,
                InstanceId = producer, RootInstanceId = producer
            }],
            OutboxRecords = [publication, publication with { OutboxRecordId = OutboxRecordId.New(), EventIdentity = "other" }],
            ProjectionOperations = [new(producer, ProjectionOperationKind.UpsertSummary)
            {
                InstanceSnapshot = new()
                {
                    InstanceId = producer, RootInstanceId = producer, DefinitionId = definition,
                    DefinitionVersion = DefinitionVersion.Initial, StreamVersion = 1, Status = WorkflowInstanceStatus.Completed,
                    CreatedAt = now, UpdatedAt = now, LastActiveAt = now, ActiveWaits = []
                }
            }]
        };
        Assert.True((await events.AppendAsync(batch, token)).IsSuccess);
        using var grant = new WorkerSettlement(scope);
        var claim = new OutboxClaimRequest(2, now, TimeSpan.FromMinutes(1)) { Capabilities = scope };
        var attempts = await outbox.ClaimAsync(claim, token);
        Assert.Equal(2, attempts.Count);
        foreach (var attempt in attempts)
        {
            Assert.True(await guard.BeginSendAsync(attempt, "billing", token));
            Assert.True(await outbox.MarkPoisonedAsync(attempt.OutboxRecordId, attempt.DispatchAttempt, "refused", null, token));
        }

        var request = new WorkflowProviderMaintenanceRequest(producer, now);
        var episodes = (await admin.QueryAsync(new(), token)).Items;
        static DeadLetterCommand Command(DeadLetter row) => new(Guid.NewGuid(), row.Store, row.Id, row.DeliveryId,
            row.Generation, row.Revision, "verified by ledger");
        var retry = Command(Assert.Single(episodes, row => row.EventId == "payment"));
        var close = Command(Assert.Single(episodes, row => row.EventId == "other"));
        var resolved = await admin.ResolveAsync(close, token);
        Assert.Equal(DeadLetterOutcome.Resolved, resolved.Outcome);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected, (await maintenance.ArchiveForMaintenanceAsync(request, token)).Disposition);

        var purge = maintenance.PurgeForMaintenanceAsync(request, token);
        var repair = admin.RedriveAsync(retry, token);
        await Task.WhenAll(purge, repair);
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Rejected, (await purge).Disposition);
        Assert.Equal(DeadLetterOutcome.Redriven, (await repair).Outcome);
        var resend = Assert.Single(await outbox.ClaimAsync(claim, token));
        Assert.True(await guard.BeginSendAsync(resend, "billing", token));
        Assert.True(await outbox.MarkAsync(resend.OutboxRecordId, resend.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.Equal(WorkflowProviderMaintenanceDisposition.Purged, (await maintenance.PurgeForMaintenanceAsync(request, token)).Disposition);
        await using var cold = durable ? Build() : null;
        var replay = (cold ?? first).GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Equal(resolved, await replay.ResolveAsync(close, token));
        Assert.Equal(await repair, await replay.RedriveAsync(retry, token));
        Assert.Equal(2, (await replay.QueryAsync(new(), token)).Items.Count);
    }
}
