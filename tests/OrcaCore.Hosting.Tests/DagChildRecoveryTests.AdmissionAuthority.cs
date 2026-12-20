using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting.Dag;
using OrcaCore.Providers.InMemory;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.TestSupport;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagChildRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AdmissionAuthority_RetainsReceiptAcrossTurnChange(bool nativeAppendCut) =>
        AdmissionAuthorityAsync(null, nativeAppendCut);

    [Theory(Explicit = true)]
    [Trait(Traits.Container, "Relational")]
    [InlineData("PostgreSql", false)]
    [InlineData("PostgreSql", true)]
    [InlineData("SqlServer", false)]
    [InlineData("SqlServer", true)]
    public async Task AdmissionAuthority_Relational(string provider, bool nativeAppendCut)
    {
        await using IDatabaseContainer database = provider switch
        {
            "PostgreSql" => new PostgreSqlBuilder("postgres:17-alpine").Build(),
            "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        await database.StartAsync(TestContext.Current.CancellationToken);
        await AdmissionAuthorityAsync(collection =>
        {
            if (provider == "PostgreSql")
                collection.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public"));
            else collection.AddOrcaCoreSqlServerDurableProvider(new(database.GetConnectionString(), "dag_authority"));
        }, nativeAppendCut);
    }

    private static async Task AdmissionAuthorityAsync(Action<IServiceCollection>? configureProvider, bool nativeAppendCut)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        var probe = new AdmissionAppendProbe();
        await using var services = ReconciliationServices(workflow, collection =>
        {
            if (configureProvider is null) collection.AddOrcaCoreInMemoryDurableProvider();
            else configureProvider(collection);
            var port = collection.Last(descriptor => descriptor.ServiceType == typeof(IWorkflowEventStore));
            collection.AddSingleton<IWorkflowEventStore>(provider =>
            {
                probe.Inner = (IWorkflowEventStore)port.ImplementationFactory!(provider);
                return probe;
            });
        });
        foreach (var initializer in services.GetServices<IHostedService>().Where(service =>
                     service.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
            await initializer.StartAsync(token);
        var bridge = services.GetRequiredService<DurableDagRunBridge>();
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var independent = probe.Inner;
        var outbox = services.GetRequiredService<IWorkflowOutboxStore>();
        var (run, originalStart) = await DagPumpRunFixture.CreateAsync(store, workflow, false, token, branches: true);
        bridge.InstallRunInput(run.Graph.Definition, typeof(int)).Should().Be(run.Graph.RunInputContractKey);
        var binding = new DurableDagWorkflowBindingV1(workflow.DefinitionId, workflow.DefinitionVersion,
            ProviderCertification.DagRunCertification.ChildFingerprint(workflow), typeof(int), typeof(int));
        var node = new DurableDagNodeContractV1(new(run.RunId, 2), binding, []);
        var input = new DurableDagMappedInputV1(42, typeof(int));
        var prepared = await bridge.PrepareMappingAsync(node, input, false, token);
        var stream = WorkflowStreamId.ForDagRun(run.RunId);
        var before = (await independent.LoadDagRunCheckpointAsync(stream, token)).Value;
        var tail = await independent.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        var childKinds = OutboxKindSelector.Including("dag-child-start-v1", "dag-child-cancel-v1", "dag-child-join-v1");
        var poll = new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5)) { KindSelector = childKinds };
        var originalClaim = (await outbox.ClaimAsync(poll, token)).Should().ContainSingle().Which;
        originalClaim.OutboxRecordId.Should().Be(originalStart.OutboxRecordId);
        originalClaim.Payload.Should().Equal(originalStart.Payload);
        async Task AssertNoEffectAsync()
        {
            var current = (await independent.LoadDagRunCheckpointAsync(stream, token)).Value;
            current.StreamVersion.Should().Be(before.StreamVersion);
            current.Payload.Should().Equal(before.Payload);
            (await independent.LoadDagRunTailAsync(stream, StreamVersion.Empty, token))
                .Should().BeEquivalentTo(tail, options => options.WithStrictOrdering());
            (await outbox.ClaimAsync(poll, token)).Should().BeEmpty();
        }

        var wrongPurpose = (await bridge.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.RunCancellation), token)).Turn!;
        string unknownFailure;
        try
        {
            Func<Task> invalid = () => bridge.AdmitPreparedMappingAsync(prepared, wrongPurpose.Fence, wrongPurpose.Version, 2, token).AsTask();
            var unexpected = (await invalid.Should().ThrowAsync<WorkflowConcurrencyException>()).Which;
            unexpected.Code.Should().Be("WF-LEGACY-CONCURRENCY");
            unexpected.Message.Should().StartWith("DAG_PROTOCOL_INVALID:");
            unknownFailure = probe.Replies.Should().ContainSingle().Which;
            unknownFailure.Should().Be(unexpected.Message);
            await AssertNoEffectAsync();
        }
        finally { await bridge.EndTurnAsync(wrongPurpose, CancellationToken.None); }
        probe.Attempts.Clear();
        probe.Replies.Clear();
        var f1 = (await bridge.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
        DurableDagTurnV1? f2 = null;

        InstanceId admittedChild;
        try
        {
            if (!nativeAppendCut)
            {
                var captured = bridge.OpenChildBridgeForTurn(f1, prepared, 1);
                (await captured.CommitMappedInputAsync(node, input, token)).Should()
                    .BeOfType<DurableDagInputCommitResultV1.CapacityDeferred>();
                probe.Attempts.Should().BeEmpty("capacity deferral reaches no append");
                await AssertNoEffectAsync();
                await bridge.EndTurnAsync(f1, token);
                f2 = (await bridge.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
                f2.Fence.Token.Should().BeGreaterThan(f1.Fence.Token);
                f2.Version.Should().Be(before.StreamVersion);
                Func<Task> retired = () => captured.CommitMappedInputAsync(node, input, token).AsTask();
                await retired.Should().ThrowAsync<WorkflowConcurrencyException>()
                    .WithMessage("The captured DAG turn is no longer active.");
                probe.Attempts.Should().BeEmpty("retired local bridge never forwards an old append");
                await AssertNoEffectAsync();
                var current = bridge.OpenChildBridgeForTurn(f2, prepared, 2);
                var accepted = (await current.CommitMappedInputAsync(node, input, token)).Should()
                    .BeOfType<DurableDagInputCommitResultV1.Committed>().Which;
                accepted.WasExisting.Should().BeFalse();
                accepted.Receipt.MappedInputFingerprint.Value.Should().Be(Convert.ToHexString(SHA256.HashData("42"u8)));
                admittedChild = accepted.Receipt.ChildInstanceId;
                probe.Attempts.Should().ContainSingle();
            }
            else
            {
                probe.HoldNext = true;
                var pending = bridge.AdmitPreparedMappingAsync(prepared, f1.Fence, f1.Version, 2, token).AsTask();
                try
                {
                    var candidate = await probe.Candidate.Task.WaitAsync(token);
                    candidate.ExpectedVersion.Should().Be(before.StreamVersion);
                    candidate.DagRun!.Fence.Should().Be(f1.Fence);
                    candidate.DagRun.Records.Should().ContainSingle().Which.ChangedNodes.Should().ContainSingle()
                        .Which.InputWrite!.Bytes.Should().Equal("42"u8.ToArray());
                    candidate.OutboxRecords.Should().ContainSingle().Which.Kind.Should().Be("dag-child-start-v1");
                    await bridge.EndTurnAsync(f1, token);
                    f2 = (await bridge.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
                    f2.Fence.Token.Should().BeGreaterThan(f1.Fence.Token);
                    f2.Version.Should().Be(before.StreamVersion);
                    probe.Proceed.TrySetResult();
                    DurableDagMutationResultV1? rejected = null;
                    var error = await Record.ExceptionAsync(async () => { rejected = await pending; });
                    probe.Replies.Should().ContainSingle().Which.Should().Be("DAG_STALE_FENCE: turn is absent, expired or replaced");
                    (await outbox.GetStateAsync(candidate.OutboxRecords.Single().OutboxRecordId, token)).HasValue.Should().BeFalse();
                    await AssertNoEffectAsync();
                    error.Should().BeNull("a recognized native stale fence must return the closed StaleFence result");
                    rejected!.Outcome.Should().Be(DurableDagMutationOutcomeV1.StaleFence);
                    var accepted = await bridge.AdmitPreparedMappingAsync(prepared, f2.Fence, f2.Version, 2, token);
                    accepted.Outcome.Should().Be(DurableDagMutationOutcomeV1.Committed);
                    admittedChild = accepted.Snapshot!.Nodes[2].ChildInstanceId!;
                    probe.Attempts.Should().HaveCount(2);
                }
                finally
                {
                    probe.Proceed.TrySetResult();
                    try { await pending.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
                    catch (Exception) { }
                }
            }
            var after = (await independent.LoadDagRunCheckpointAsync(stream, token)).Value;
            var winningBatch = probe.Attempts.Last();
            winningBatch.ExpectedVersion.Should().Be(before.StreamVersion);
            winningBatch.DagRun!.Fence.Should().Be(f2!.Fence);
            after.StreamVersion.Should().Be(before.StreamVersion.Next());
            var records = await independent.LoadDagRunTailAsync(stream, before.StreamVersion, token);
            var admitted = records.Should().ContainSingle().Which;
            admitted.Kind.Should().Be(DagRunRecordKindV1.InputAdmitted);
            var change = admitted.ChangedNodes.Should().ContainSingle().Which;
            change.Ordinal.Should().Be(2);
            change.State.Should().Be(DagNodeStateV1.StartAuthorized);
            change.InputWrite!.Bytes.Should().Equal("42"u8.ToArray());
            change.InputWrite.Fingerprint.Should().Be(Convert.ToHexString(SHA256.HashData("42"u8)));
            change.ChildInstanceId.Should().Be(admittedChild);
            admittedChild.Value.Should().Be(DagPumpRunFixture.ChildId(run.RunId, 2));
            var afterRun = await DagPumpRunFixture.ReadAsync(independent, run.RunId, token);
            afterRun.Nodes.Take(2).Should().BeEquivalentTo(run.Nodes.Take(2), options => options.WithStrictOrdering());
            afterRun.Nodes[2].State.Should().Be(DagNodeStateV1.StartAuthorized);
            afterRun.Nodes[2].ChildInstanceId.Should().Be(admittedChild);
            afterRun.Nodes[2].Input!.Bytes.Should().Equal("42"u8.ToArray());
            afterRun.Nodes[2].Input!.Fingerprint.Should().Be(change.InputWrite.Fingerprint);
            var actualStart = (await outbox.ClaimAsync(poll, token)).Should().ContainSingle().Which;
            actualStart.OutboxRecordId.Should().Be(winningBatch.OutboxRecords.Single().OutboxRecordId);
            actualStart.Kind.Should().Be("dag-child-start-v1");
            actualStart.DagRunOwner.Should().Be(run.RunId);
            actualStart.RecipientHostId.Should().BeNull();
            actualStart.DagRunSubscriptionId.Should().BeNull();
            actualStart.Payload.Should().Equal(Encoding.UTF8.GetBytes($"{{\"version\":1,\"runId\":\"{run.RunId:D}\",\"ordinal\":2}}"));
            (await outbox.GetStateAsync(originalStart.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Claimed);
            foreach (var ordinal in Enumerable.Range(0, 3))
            {
                var child = InstanceId.Parse(DagPumpRunFixture.ChildId(run.RunId, ordinal).ToString("D"));
                (await independent.LoadTailAsync(new(child), StreamVersion.Empty, token)).Should().BeEmpty();
                (await independent.LoadCheckpointAsync(child, token)).HasValue.Should().BeFalse();
            }
            probe.Replies.Count(reply => reply == "Committed").Should().Be(1);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                nativeAppendCut, run.RunId, oldFence = f1.Fence.Token, newFence = f2!.Fence.Token,
                beforeVersion = before.StreamVersion.Value, afterVersion = after.StreamVersion.Value,
                admittedChild = admittedChild.Value, nativeStoreType = independent.GetType().FullName,
                actualStartId = actualStart.OutboxRecordId.Value, originalStartId = originalStart.OutboxRecordId.Value,
                nativeReplies = probe.Replies, unknownPurposeFailure = unknownFailure,
                checkpointSha256 = Convert.ToHexString(SHA256.HashData(after.Payload))
            }));
        }
        finally
        {
            probe.Proceed.TrySetResult();
            if (f2 is not null) await bridge.EndTurnAsync(f2, CancellationToken.None);
            await bridge.EndTurnAsync(f1, CancellationToken.None);
        }
    }

    private sealed class AdmissionAppendProbe : DagEventStoreProbe
    {
        internal bool HoldNext { get; set; }
        internal TaskCompletionSource<ProviderCommitBatch> Candidate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<ProviderCommitBatch> Attempts { get; } = [];
        internal List<string> Replies { get; } = [];

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var target = batch.DagRun?.Records.Any(record => record.Kind == DagRunRecordKindV1.InputAdmitted &&
                record.ChangedNodes.Any(node => node.Ordinal == 2)) == true;
            if (target)
            {
                Attempts.Add(batch);
                if (HoldNext)
                {
                    HoldNext = false;
                    Candidate.TrySetResult(batch);
                    await Proceed.Task.WaitAsync(token);
                }
            }
            var result = await base.AppendAsync(batch, token);
            if (target) Replies.Add(result.IsSuccess ? "Committed" : result.Error.Message);
            return result;
        }
    }
}
