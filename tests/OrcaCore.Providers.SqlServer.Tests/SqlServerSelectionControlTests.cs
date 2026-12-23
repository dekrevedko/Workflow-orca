using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.ProviderCertification;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Trait("AC", "AC-698")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerSelectionControlTests(SqlServerContainerFixture database)
{
    private readonly string schema = SqlServerContainerFixture.CreateSchemaName();

    private ServiceProvider Build() => new ServiceCollection()
        .AddOrcaCoreSqlServerDurableProvider(new(database.ConnectionString, schema)).BuildServiceProvider();

    private static OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, [1]);

    [Fact]
    public async Task DirectReadsPreserveOrdinalWhileWorkersRotateReleasedRows()
    {
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        var first = new OutboxWrite(new(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")), "status", [1]);
        var second = new OutboxWrite(new(Guid.Parse("00000000-0000-0000-0000-000000000001")), "status", [2]);
        foreach (var row in new[] { first, second })
        {
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(InstanceId.Parse(Guid.CreateVersion7().ToString())),
                ExpectedVersion = StreamVersion.Empty,
                OutboxRecords = [row]
            }, token)).IsSuccess);
        }

        // The lower record ID was inserted second. Releasing the first row
        // advances its worker turn without changing its original ordinal.
        var direct = new OutboxClaimRequest(1, default, TimeSpan.FromMinutes(1))
        {
            KindSelector = OutboxKindSelector.Including("status", OutboxKinds.Continue)
        };
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var row = Assert.Single(await work.ClaimAsync(direct, token));
            Assert.Equal(first.OutboxRecordId, row.OutboxRecordId);
            Assert.Equal(attempt, row.DispatchAttempt);
            Assert.True(await work.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));
        }
        var worker = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1, grouped: false)
            with { KindSelector = direct.KindSelector };
        var rotated = Assert.Single(await work.ClaimAsync(worker, token));
        Assert.Equal(second.OutboxRecordId, rotated.OutboxRecordId);
        Assert.Equal(1, rotated.DispatchAttempt);
        Assert.True(await work.MarkAsync(rotated.OutboxRecordId, rotated.DispatchAttempt, OutboxRecordState.Dispatched, token));
        var remaining = Assert.Single(await work.ClaimAsync(worker, token));
        Assert.Equal(first.OutboxRecordId, remaining.OutboxRecordId);
        Assert.Equal(3, remaining.DispatchAttempt);
        Assert.True(await work.MarkAsync(remaining.OutboxRecordId, remaining.DispatchAttempt, OutboxRecordState.Dispatched, token));
        Assert.Empty(await work.ClaimAsync(direct, token));
    }

    [Fact]
    public async Task NonemptyPagesStillRepairEarlierMissingActivation()
    {
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        var fixture = ProviderNativeFaultCertification.WorkflowBatch();
        var start = Assert.IsType<WorkflowStartedEvent>(fixture.Events[0]) with
        {
            DefinitionFingerprint = "plan", ContractDigest = "digest"
        };
        var execution = $"{start.DefinitionId.Value:N}/{start.DefinitionVersion.Value}/plan/digest";
        var request = GroupedContinuationProbe.Request(root, execution, 1, 0, 1, 1);
        var hidden = Assert.Single(GroupedContinuationProbe.Batch(fixture.StreamId.InstanceId, execution, Wake()).OutboxRecords);
        Assert.True((await events.AppendAsync(new ProviderCommitBatch
        {
            StreamId = fixture.StreamId, ExpectedVersion = StreamVersion.Empty,
            Events = [start], OutboxRecords = [hidden]
        }, token)).IsSuccess);
        var ready = new[] { Wake(), Wake(), Wake() };
        foreach (var row in ready)
        {
            var batch = GroupedContinuationProbe.Batch(InstanceId.Parse(Guid.CreateVersion7().ToString()), execution, row);
            Assert.True((await events.AppendAsync(batch, token)).IsSuccess);
        }

        // The initial page has work and a repair owner. The next poll must run
        // that repair before it takes more work from the still-nonempty queue.
        foreach (var expected in new[] { ready[0], hidden, ready[1], ready[2] })
        {
            var row = Assert.Single(await work.ClaimAsync(request, token));
            Assert.Equal(expected.OutboxRecordId, row.OutboxRecordId);
            Assert.Equal(1, row.DispatchAttempt);
            Assert.True(await work.MarkAsync(row.OutboxRecordId, row.DispatchAttempt, OutboxRecordState.Dispatched, token));
        }
    }

    [Fact]
    public async Task ClockRollbackRevalidatesLeaseOutsideTheLoadedPage()
    {
        var token = TestContext.Current.CancellationToken;
        await using var root = Build();
        var events = root.GetRequiredService<IWorkflowEventStore>();
        var work = root.GetRequiredService<IWorkflowOutboxStore>();
        var request = GroupedContinuationProbe.Request(root, "plan", 1, 0, 1, 1);
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var first = Wake();
        var second = Wake();
        Assert.True((await events.AppendAsync(GroupedContinuationProbe.Batch(id, "plan", first, second), token)).IsSuccess);
        Assert.Equal(first.OutboxRecordId, Assert.Single(await work.ClaimAsync(request, token)).OutboxRecordId);

        // Isolate the SQL membership witness and final engine time check.
        // The older lease has rotated behind the sibling and is outside this page.
        await using var db = new SqlConnection(database.ConnectionString);
        await db.OpenAsync(token);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(token);
        await using var read = new SqlCommand(
            $"select claimed_until from [{schema}].orcacore_workflow_records where record_id=@first", db, tx);
        read.Parameters.AddWithValue("@first", first.OutboxRecordId.Value);
        var expiry = Assert.IsType<DateTimeOffset>(await read.ExecuteScalarAsync(token));
        var records = new SqlServerWorkflowRecords(db, tx, $"[{schema}].");
        await records.LoadWorkAsync(request, null, null, 0, () => expiry.AddSeconds(1), token);
        Assert.Equal(second.OutboxRecordId, Assert.Single(records.Snapshot().Outbox).Write.OutboxRecordId);
        var engine = records.Open(TimeProvider.System);
        engine.Targets[id.Value] = ("plan", true);
        engine.ClaimTime = expiry.AddMilliseconds(-1);
        Assert.Empty(await engine.ClaimAsync(request, token));
        engine.ClaimTime = expiry;
        Assert.Equal(second.OutboxRecordId, Assert.Single(await engine.ClaimAsync(request, token)).OutboxRecordId);
        await tx.RollbackAsync(token);
        Assert.Equal(OutboxRecordState.Pending, (await work.GetStateAsync(second.OutboxRecordId, token)).Value);
    }
}
