using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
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
    [Fact]
    public Task ForeignReceipt_RequiresTheReceivingCoordinatorsOwnMint() => ForeignReceiptAsync(null);

    [Theory(Explicit = true)]
    [Trait(Traits.Container, "Relational")]
    [InlineData("PostgreSql")]
    [InlineData("SqlServer")]
    public async Task ForeignReceipt_Relational(string provider)
    {
        await using IDatabaseContainer database = provider switch
        {
            "PostgreSql" => new PostgreSqlBuilder("postgres:17-alpine").Build(),
            "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        await database.StartAsync(TestContext.Current.CancellationToken);
        await ForeignReceiptAsync(collection =>
        {
            if (provider == "PostgreSql") collection.AddOrcaCorePostgreSqlDurableProvider(new(database.GetConnectionString(), "public"));
            else collection.AddOrcaCoreSqlServerDurableProvider(new(database.GetConnectionString(), "dag_foreign"));
        });
    }

    private static async Task ForeignReceiptAsync(Action<IServiceCollection>? configureProvider)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        await using var first = ReconciliationServices(workflow, configureProvider);
        var events = first.GetRequiredService<IWorkflowEventStore>();
        await using var second = ReconciliationServices(workflow, configureProvider ?? (collection =>
            collection.AddOrcaCoreInMemoryDurableProvider().AddSingleton(events.GetType(), events)));
        foreach (var root in new[] { first, second })
            foreach (var initializer in root.GetServices<IHostedService>().Where(service =>
                         service.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
                await initializer.StartAsync(token);
        var independent = second.GetRequiredService<IWorkflowEventStore>();
        var outbox = second.GetRequiredService<IWorkflowOutboxStore>();
        var a = first.GetRequiredService<DurableDagRunBridge>();
        var b = second.GetRequiredService<DurableDagRunBridge>();
        ReferenceEquals(a, b).Should().BeFalse();
        ReferenceEquals(first.GetRequiredService<DurableDagAdmission>(), second.GetRequiredService<DurableDagAdmission>()).Should().BeFalse();
        var (run, originalStart) = await DagPumpRunFixture.CreateAsync(events, workflow, false, token, branches: true);
        foreach (var bridge in new[] { a, b })
            bridge.InstallRunInput(run.Graph.Definition, typeof(int)).Should().Be(run.Graph.RunInputContractKey);
        var binding = new DurableDagWorkflowBindingV1(workflow.DefinitionId, workflow.DefinitionVersion,
            ProviderCertification.DagRunCertification.ChildFingerprint(workflow), typeof(int), typeof(int));
        var node = new DurableDagNodeContractV1(new(run.RunId, 2), binding, []);
        var input = new DurableDagMappedInputV1(42, typeof(int));
        var foreign = await a.PrepareMappingAsync(node, input, false, token);
        var stream = WorkflowStreamId.ForDagRun(run.RunId);
        var before = (await independent.LoadDagRunCheckpointAsync(stream, token)).Value;
        var tail = await independent.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
        var poll = new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(5))
        { KindSelector = OutboxKindSelector.Including("dag-child-start-v1", "dag-child-cancel-v1", "dag-child-join-v1") };
        (await outbox.ClaimAsync(poll, token)).Should().ContainSingle().Which.OutboxRecordId.Should().Be(originalStart.OutboxRecordId);
        var firstTurn = (await a.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
        try
        {
            (await a.AdmitPreparedMappingAsync(foreign, firstTurn.Fence, firstTurn.Version, 1, token)).Outcome
                .Should().Be(DurableDagMutationOutcomeV1.CapacityDeferred, "A registered this exact strongly referenced object");
        }
        finally { await a.EndTurnAsync(firstTurn, CancellationToken.None); }
        var secondTurn = (await b.BeginTurnAsync(new(run.RunId, Guid.NewGuid(), DurableDagTurnPurposeV1.Admission), token)).Turn!;
        try
        {
            secondTurn.Fence.OwnerId.Should().NotBe(firstTurn.Fence.OwnerId);
            secondTurn.Fence.Token.Should().BeGreaterThan(firstTurn.Fence.Token);
            secondTurn.Version.Should().Be(before.StreamVersion);
            (await b.AdmitPreparedMappingAsync(foreign, secondTurn.Fence, secondTurn.Version, 2, token)).Outcome
                .Should().Be(DurableDagMutationOutcomeV1.IntegrityConflict, "another coordinator registered the same object, not a clone");
            (await independent.LoadDagRunCheckpointAsync(stream, token)).Value.Payload.Should().Equal(before.Payload);
            (await independent.LoadDagRunTailAsync(stream, StreamVersion.Empty, token))
                .Should().BeEquivalentTo(tail, options => options.WithStrictOrdering());
            (await outbox.ClaimAsync(poll, token)).Should().BeEmpty();

            var own = await b.PrepareMappingAsync(node, input, false, token);
            ReferenceEquals(foreign, own).Should().BeFalse();
            own.ImmutableInputsFingerprint.Should().Be(foreign.ImmutableInputsFingerprint);
            var accepted = await b.AdmitPreparedMappingAsync(own, secondTurn.Fence, secondTurn.Version, 2, token);
            accepted.Outcome.Should().Be(DurableDagMutationOutcomeV1.Committed);
            accepted.Version.Should().Be(before.StreamVersion.Next());
            var stored = await DagPumpRunFixture.ReadAsync(independent, run.RunId, token);
            stored.Nodes.Take(2).Should().BeEquivalentTo(run.Nodes.Take(2), options => options.WithStrictOrdering());
            stored.Nodes[2].State.Should().Be(DagNodeStateV1.StartAuthorized);
            stored.Nodes[2].Input!.Bytes.Should().Equal("42"u8.ToArray());
            stored.Nodes[2].Input!.Fingerprint.Should().Be(Convert.ToHexString(SHA256.HashData("42"u8)));
            stored.Nodes[2].ChildInstanceId!.Value.Should().Be(DagPumpRunFixture.ChildId(run.RunId, 2));
            var appended = (await independent.LoadDagRunTailAsync(stream, before.StreamVersion, token)).Should().ContainSingle().Which;
            appended.Kind.Should().Be(DagRunRecordKindV1.InputAdmitted);
            appended.ChangedNodes.Should().ContainSingle().Which.ChildInstanceId.Should().Be(stored.Nodes[2].ChildInstanceId);
            var start = (await outbox.ClaimAsync(poll, token)).Should().ContainSingle().Which;
            start.Kind.Should().Be("dag-child-start-v1");
            start.DagRunOwner.Should().Be(run.RunId);
            start.Payload.Should().Equal(Encoding.UTF8.GetBytes($"{{\"version\":1,\"runId\":\"{run.RunId:D}\",\"ordinal\":2}}"));
            foreach (var ordinal in Enumerable.Range(0, 3))
            {
                var child = InstanceId.Parse(DagPumpRunFixture.ChildId(run.RunId, ordinal).ToString("D"));
                (await independent.LoadTailAsync(new(child), StreamVersion.Empty, token)).Should().BeEmpty();
                (await independent.LoadCheckpointAsync(child, token)).HasValue.Should().BeFalse();
            }
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                run.RunId, firstOwner = firstTurn.Fence.OwnerId, receivingOwner = secondTurn.Fence.OwnerId,
                rejectedVersion = before.StreamVersion.Value, acceptedVersion = accepted.Version!.Value.Value,
                nativeStore = independent.GetType().FullName, actualStart = start.OutboxRecordId.Value,
                child = stored.Nodes[2].ChildInstanceId!.Value,
                checkpointSha256 = Convert.ToHexString(SHA256.HashData((await independent.LoadDagRunCheckpointAsync(stream, token)).Value.Payload))
            }));
        }
        finally { await b.EndTurnAsync(secondTurn, CancellationToken.None); }
        GC.KeepAlive(foreign);
    }
}
