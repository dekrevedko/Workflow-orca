using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class LeaseConfirmationRaceTests
{
    [Fact(Explicit = true)]
    [Trait(Traits.Container, "PostgreSql")]
    [Trait("AC", "AC-708")]
    public Task PostgreSqlAutonomousConfirmationRepair() => AutonomousConfirmationRepair("PostgreSql");

    [Fact(Explicit = true)]
    [Trait(Traits.Container, "SqlServer")]
    [Trait("AC", "AC-708")]
    public Task SqlServerAutonomousConfirmationRepair() => AutonomousConfirmationRepair("SqlServer");

    private static async Task AutonomousConfirmationRepair(string provider)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        await using IDatabaseContainer database = provider switch
        {
            "PostgreSql" => new PostgreSqlBuilder("postgres:17-alpine").Build(),
            "SqlServer" => new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build(),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        await database.StartAsync(token);
        var directory = Directory.CreateTempSubdirectory("orca-autonomous-");
        try
        {
            foreach (var phase in new[] { "prepared", "accepted", "published", "reopened" })
            {
                await using var worker = new ConfirmationWorker(phase, provider, database.GetConnectionString(),
                    directory.FullName, false, false, nameof(AutonomousWorker));
                if (phase == "reopened")
                    await worker.ExpectPassAsync("reopened.json", token);
                else
                {
                    await worker.WaitForMarkerAsync(phase + ".json", token);
                    await worker.KillAsync();
                }
                TestContext.Current.TestOutputHelper!.WriteLine($"{provider} {phase} pid={worker.Id}");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public static bool IsAutonomousWorker => Environment.GetEnvironmentVariable("ORCA_CONFIRM_PHASE")
        is "prepared" or "accepted" or "published" or "reopened";

    [Fact(Explicit = true, SkipUnless = nameof(IsAutonomousWorker), Skip = "Invoked by the autonomous recovery controller.")]
    public async Task AutonomousWorker()
    {
        var token = TestContext.Current.CancellationToken;
        var phase = Environment.GetEnvironmentVariable("ORCA_CONFIRM_PHASE")!;
        var directory = Environment.GetEnvironmentVariable("ORCA_CONFIRM_DIRECTORY")!;
        var workflow = Workflow.Durable<int>(DefinitionId.Parse("d85c8ea3-b738-4cc2-a66d-04102a5762f5"), DefinitionVersion.Initial)
            .Init<int>(value => value)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)),
                lease => lease.Then<ProtectedStep>())
            .End(state => state.Value).Build();
        await using var host = await CreateConfirmationHostAsync(Environment.GetEnvironmentVariable("ORCA_CONFIRM_DB")!,
            Environment.GetEnvironmentVariable("ORCA_CONFIRM_CONNECTION")!, workflow, token);
        var seed = phase == "prepared" ? await SeedConfirmationAsync(host, workflow, token)
            : await ReadPhaseAsync<Seed>(directory, "prepared.json", token);
        var occurrence = LeaseProtectionToken.Parse(seed.OwnerToken);
        var gate = host.GetRequiredService<ConfirmationAppendGate>();
        if (phase == "prepared")
        {
            gate.BeforeWrite = async (expected, checks, record) =>
            {
                await CheckProposal(seed, expected, checks, record, WinnerId);
                await WritePhaseAsync(directory, "prepared.json", seed, token);
                await AwaitSignalAsync(directory, "never", token);
            };
        }
        else
        {
            var handle = host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(workflow.Reference);
            // Starting the original instance is an ordinary recovery entry point.
            // No caller resubmits a confirmation after the provider commits.
            var started = await handle.StartOrGetAsync(1, StartIdempotencyKey.Create("owner-a"), token);
            Assert.Equal(seed.Owner, started.GetHandleOrThrow().InstanceId.Value);
            if (phase == "accepted")
            {
                await AssertGapAsync(host, seed, token);
                var pools = host.GetRequiredService<IResourcePoolStore>();
                Assert.False((await pools.GetReleaseEvidenceAsync(occurrence, token)).HasValue);
                Assert.False((await pools.GetConfirmationBindingAsync(WinnerId, token)).HasValue);
                var pool = (await pools.GetPoolAsync(Pool.Value, token)).Value;
                Assert.Equal(seed.OwnerTicket, Assert.Single(pool.HeldTickets).TicketId);
                Assert.Equal(seed.WaiterId, Assert.Single(pool.QueuedWaiters).WaiterId);
                gate.AfterWrite = async (result, record) =>
                {
                    var version = Assert.IsType<ResourceGovernanceAppendResult.Committed>(result).Version;
                    Assert.Equal(seed.GovernanceVersion + 1, version);
                    await AssertGapAsync(host, seed, token);
                    var promoted = await AssertTransferAsync(host, seed, token);
                    await WritePhaseAsync(directory, "accepted.json",
                        new Committed(Environment.ProcessId, promoted.TicketId, version, record.Checksum), token);
                    await AwaitSignalAsync(directory, "never", token);
                };
            }
            else
            {
                var accepted = await ReadPhaseAsync<Committed>(directory, "accepted.json", token);
                Assert.Equal(accepted.PromotedTicket, (await AssertTransferAsync(host, seed, token)).TicketId);
                var checkpoint = await ReadCheckpointAsync(host, seed.Owner, token);
                Assert.Equal(WorkflowInstanceStatus.Terminated, checkpoint.Status);
                Assert.Equal(seed.OwnerVersion + 1, checkpoint.StreamVersion.Value);
                Assert.Equal("Released", Obligation(checkpoint).LeasePhase);
                Assert.Equal(WinnerId.Value, Obligation(checkpoint).AcceptedConfirmationId);
                var head = await host.GetRequiredService<IDurableResourceGovernanceStore>().LoadLatestAsync(Partition, token);
                Assert.Equal(accepted.Version, head.Version);
                Assert.Equal(accepted.Checksum, head.Record!.Checksum);
                await WritePhaseAsync(directory, phase + ".json", new { WorkerPid = Environment.ProcessId }, token);
                if (phase == "published") await AwaitSignalAsync(directory, "never", token);
                return;
            }
        }

        await host.GetRequiredService<IDurableResourceLeaseRecovery>().ConfirmProtectedWorkStoppedAsync(occurrence, WinnerId, token);
        Assert.Fail("The confirmer returned before the expected process interruption.");
    }
}
