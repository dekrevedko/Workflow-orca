using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Dag.ProcessProbe;

internal static class CompanionUnlabelledJobScenario
{
    private const string Original = "original";
    private const string Successor = "successor";
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("unlabelled-job");
    private static readonly WorkflowEventContract Finish =
        WorkflowEventContract.Create(EventName.Create("unlabelled-job-finish"), EventContractVersion.Initial);

    internal static async Task RunAsync(string phase, string provider, string connection, string schema, string jobPath,
        CancellationToken token)
    {
        var api = new FakeJobApi(jobPath);
        var definition = Workflow.Durable<string>(DefinitionId.Parse("8dd07583-ec16-4d33-89a2-88171ea4c76f"), DefinitionVersion.Initial)
            .Init<string>(key => key)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), lease => lease
                .Then<CreateJob>().WithStepTimeout(TimeSpan.FromMinutes(2))
                .Wait(Finish, state => CorrelationId.Create(state.Value)))
            .End(state => state.Value).Build();
        var cancelled = new TaskCompletionSource<InstanceId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = new TaskCompletionSource<InstanceId>(TaskCreationOptions.RunContinuationsAsynchronously);
        var successorEntry = new TaskCompletionSource<LeaseProtectionToken>(TaskCreationOptions.RunContinuationsAsynchronously);

        IHost CreateHost(bool ownsDefinition) => Host.CreateDefaultBuilder().ConfigureLogging(log => log.ClearProviders())
            .ConfigureServices(services =>
            {
                if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
                else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
                if (ownsDefinition)
                {
                    var store = services.Single(service => service.ServiceType == typeof(IWorkflowEventStore));
                    services.AddSingleton(sp => new DagDiamondEventProbe(
                        (IWorkflowEventStore)store.ImplementationFactory!(sp), sp.GetRequiredService<IWorkflowInboxStore>())
                    {
                        AfterCommit = batch =>
                        {
                            foreach (var fact in batch.Events)
                            {
                                if (fact is WorkflowResourcePoolQueuedEvent wait) queued.TrySetResult(wait.InstanceId);
                                if (fact is WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Cancelled } end)
                                    cancelled.TrySetResult(end.InstanceId);
                            }
                        }
                    });
                    services.AddSingleton<IWorkflowEventStore>(sp => sp.GetRequiredService<DagDiamondEventProbe>());
                    services.AddSingleton(api);
                    services.AddSingleton(successorEntry);
                    services.AddTransient<CreateJob>();
                }
                services.AddOrcaCoreEventReader(Finish);
                var engine = services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
                {
                    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                    ResourcePools = new()
                    {
                        PartitionId = ResourceGovernancePartitionId.Create("unlabelled-job-partition"),
                        Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
                    }
                });
                if (ownsDefinition) engine.AddWorkflow(definition);
            }).Build();
        DurableDefinitionHandle<string, string> Bind(IServiceProvider services) =>
            services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

        using var host = CreateHost(ownsDefinition: true);
        if (phase == "companion-label-cut")
        {
            await host.StartAsync(token);
            await Bind(host.Services).StartOrGetAsync(Original, StartIdempotencyKey.Create(Original), token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return;
        }

        var job = await api.ReadAsync(token);
        job.CreatorPid.Should().NotBe(Environment.ProcessId);
        job.ProtectionLabel.Should().BeNull();
        job.State.Should().Be(JobState.Running);
        var original = InstanceId.Parse(job.Instance);
        var owner = await Bind(host.Services).GetInstanceAsync(original, token);
        var committed = (await host.Services.GetRequiredService<IWorkflowEventStore>().LoadCheckpointAsync(original, token)).Value;
        DurableExecutionEnvelopeV2.Deserialize(committed.Payload).Fibers.Should().ContainSingle(fiber => fiber.AttemptInFlight)
            .Which.LogicalOperationKey.Should().Be(job.Operation);
        var pools = host.Services.GetRequiredService<IResourcePoolStore>();
        var initial = (await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets.Should().ContainSingle().Subject;
        initial.HolderInstanceId.Should().Be(original);
        initial.ReviewMarked.Should().BeFalse();

        var successor = (await Bind(host.Services).StartOrGetAsync(Successor, StartIdempotencyKey.Create(Successor), token)).GetHandleOrThrow();
        (await queued.Task.WaitAsync(token)).Should().Be(successor.InstanceId);
        await AssertHeldAndQueuedAsync(pools, initial, successor.InstanceId, token);
        successorEntry.Task.IsCompleted.Should().BeFalse();

        // Drive the provider's real sweep at the ticket's logical due time.
        var reviewAt = initial.ReviewDeadline!.Value;
        var marked = initial with { ReviewMarked = true };
        (await pools.ExpireTicketsAsync(reviewAt, token)).ExpiredTickets.Should().Equal(new ResourcePoolExpiredTicket(marked, reviewAt));
        (await pools.ExpireTicketsAsync(reviewAt, token)).ExpiredTickets.Should().BeEmpty();
        await AssertHeldAndQueuedAsync(pools, marked, successor.InstanceId, token);
        successorEntry.Task.IsCompleted.Should().BeFalse();

        (await owner.RequestCancellationAsync(token)).Should().Be(WorkflowCancellationRequestStatus.Requested);
        await host.StartAsync(token);
        (await cancelled.Task.WaitAsync(token)).Should().Be(original);
        (await owner.GetSnapshotAsync(token)).Status.Should().Be(WorkflowInstanceStatus.Cancelled);
        await AssertHeldAndQueuedAsync(pools, marked, successor.InstanceId, token);
        successorEntry.Task.IsCompleted.Should().BeFalse();

        using var trusted = CreateHost(ownsDefinition: false);
        var diagnostics = trusted.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var recovery = trusted.Services.GetRequiredService<IDurableResourceLeaseRecovery>();
        var trustedPool = (await trusted.Services.GetRequiredService<IResourcePoolStore>().GetPoolAsync(Pool.Value, token)).Value;
        trustedPool.ExpiredTickets.Should().Equal(new ResourcePoolExpiredTicket(marked, reviewAt));
        var reconciler = new Reconciler(diagnostics, recovery, api);
        var quarantine = await reconciler.FindAsync(token);
        quarantine.InstanceId.Should().Be(original);
        var discovered = quarantine.Tickets.Should().ContainSingle().Subject;
        discovered.TicketId.Should().Be(initial.TicketId.ToString("N"));
        discovered.ProviderGeneration.Should().Be(initial.ProviderGeneration);
        discovered.ReviewDeadline.Should().Be(reviewAt);
        discovered.ReviewMarked.Should().BeTrue();

        // The API admits cancellation but still reports the same incarnation as running.
        (await api.RequestDeleteAsync(token)).State.Should().Be(JobState.DeletionAcknowledged);
        (await reconciler.ConfirmIfStoppedAsync(quarantine, token)).Should().BeNull();
        api.ShowReplacementTerminal = true;
        (await reconciler.ConfirmIfStoppedAsync(quarantine, token)).Should().BeNull();
        api.ShowReplacementTerminal = false;
        await AssertHeldAndQueuedAsync(pools, marked, successor.InstanceId, token);
        successorEntry.Task.IsCompleted.Should().BeFalse();
        (await pools.GetReleaseEvidenceAsync(quarantine.ProtectionToken, token)).HasValue.Should().BeFalse();

        await api.MarkTerminalAsync(token);
        (await reconciler.ConfirmIfStoppedAsync(quarantine, token)).Should().Be(ProtectedWorkStopConfirmationStatus.Released);
        var release = (await pools.GetReleaseEvidenceAsync(quarantine.ProtectionToken, token)).Value;
        release.ReleasedTickets.Should().Equal(marked);
        var bound = release.ConfirmationId!;
        (await reconciler.ConfirmIfStoppedAsync(quarantine, token)).Should().Be(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed);
        (await recovery.ConfirmProtectedWorkStoppedAsync(quarantine.ProtectionToken, StopConfirmationId.Create("second-proof"), token))
            .Should().Be(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed);

        var live = await successorEntry.Task.WaitAsync(token);
        var waitRegistered = await host.Services.GetRequiredService<DagDiamondEventProbe>().WaitRegisteredAsync(Successor, token);
        var successorTicket = (await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets.Should().ContainSingle().Subject;
        successorTicket.HolderInstanceId.Should().Be(successor.InstanceId);
        successorTicket.TicketId.Should().NotBe(initial.TicketId);
        (await recovery.ConfirmProtectedWorkStoppedAsync(live, StopConfirmationId.Create("unbound-live"), token))
            .Should().Be(ProtectedWorkStopConfirmationStatus.NotConfirmable);
        (await recovery.ConfirmProtectedWorkStoppedAsync(live, bound, token))
            .Should().Be(ProtectedWorkStopConfirmationStatus.ConfirmationConflict);
        (await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets.Should().Equal(successorTicket);

        var finish = WorkflowInboundEvent.Create(Finish, EventId.Create("successor-finish"), waitRegistered.CorrelationId,
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(successor.InstanceId));
        (await host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(finish, token))
            .Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        (await successor.WaitForOutputAsync(token)).Should().Be(Successor);
        (await pools.GetPoolAsync(Pool.Value, token)).Value.HeldTickets.Should().BeEmpty();
        (await recovery.ConfirmProtectedWorkStoppedAsync(live, StopConfirmationId.Create("normally-released"), token))
            .Should().Be(ProtectedWorkStopConfirmationStatus.TokenNotFound);
        await host.StopAsync(token);
    }

    private static async Task AssertHeldAndQueuedAsync(IResourcePoolStore pools, ResourcePoolTicket expected, InstanceId successor,
        CancellationToken token)
    {
        var pool = (await pools.GetPoolAsync(Pool.Value, token)).Value;
        pool.HeldTickets.Should().Equal(expected);
        pool.AvailableCapacity.Should().Be(0);
        pool.QueuedWaiters.Should().ContainSingle().Which.HolderInstanceId.Should().Be(successor);
    }

    private sealed class Reconciler(IDurableResourceLeaseDiagnostics diagnostics, IDurableResourceLeaseRecovery recovery, FakeJobApi api)
    {
        internal async Task<DurableResourceLeaseObligationSnapshot> FindAsync(CancellationToken token)
        {
            var quarantines = new List<DurableResourceLeaseObligationSnapshot>();
            await foreach (var row in diagnostics.EnumerateOutstandingAsync(token))
                if (row.Status == DurableResourceLeaseObligationStatus.Quarantined) quarantines.Add(row);
            return quarantines.Should().ContainSingle().Subject;
        }

        internal async ValueTask<ProtectedWorkStopConfirmationStatus?> ConfirmIfStoppedAsync(DurableResourceLeaseObligationSnapshot lease,
            CancellationToken token)
        {
            var name = FakeJobApi.NameFor(lease.ProtectionToken);
            var submitted = await api.ReadAsync(token);
            var observed = await api.ObserveAsync(token);
            if (submitted.Name != name || observed.Name != name || observed.Uid != submitted.Uid ||
                observed.Operation != submitted.Operation || observed.State != JobState.Terminal) return null;
            return await recovery.ConfirmProtectedWorkStoppedAsync(lease.ProtectionToken, StopConfirmationId.Create($"stop-{submitted.Uid}"), token);
        }
    }

    private enum JobState { Running, DeletionAcknowledged, Terminal }
    private sealed record Job(string Name, string Uid, string Instance, string Operation, int CreatorPid, string? ProtectionLabel,
        JobState State);

    // The file is fake cluster state outside the worker. The submitter dies before the separate label write.
    private sealed class FakeJobApi(string path)
    {
        internal bool ShowReplacementTerminal { get; set; }

        internal static string NameFor(LeaseProtectionToken token)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token.Value)));
            return $"job-{hash[..32]}";
        }

        internal async Task<Job> ReadAsync(CancellationToken token) =>
            JsonSerializer.Deserialize<Job>(await File.ReadAllBytesAsync(path, token))!;

        internal async Task<Job> ObserveAsync(CancellationToken token)
        {
            var original = await ReadAsync(token);
            return ShowReplacementTerminal ? original with { Uid = "replacement-incarnation", State = JobState.Terminal } : original;
        }

        internal async Task CreateAndLabelAsync(InstanceId instance, string operation, LeaseProtectionToken protection,
            Func<CancellationToken, Task> beforeLabel, CancellationToken token)
        {
            var job = new Job(NameFor(protection), Guid.NewGuid().ToString("N"), instance.ToString(),
                operation, Environment.ProcessId, null, JobState.Running);
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(file, job, cancellationToken: token);
            await beforeLabel(token);
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(job with { ProtectionLabel = protection.Value }), token);
        }

        internal Task<Job> RequestDeleteAsync(CancellationToken token) => TransitionAsync(JobState.Running, JobState.DeletionAcknowledged, token);
        internal Task<Job> MarkTerminalAsync(CancellationToken token) => TransitionAsync(JobState.DeletionAcknowledged, JobState.Terminal, token);

        private async Task<Job> TransitionAsync(JobState from, JobState to, CancellationToken token)
        {
            var prior = await ReadAsync(token);
            prior.State.Should().Be(from);
            var next = prior with { State = to };
            await File.WriteAllBytesAsync(path, JsonSerializer.SerializeToUtf8Bytes(next), token);
            return next;
        }
    }

    private sealed class CreateJob(FakeJobApi api, TaskCompletionSource<LeaseProtectionToken> successorEntry) : IStep<string>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            if (context.State == Successor)
            {
                successorEntry.TrySetResult(context.ResourceLease!.ProtectionToken);
                return new StepResult.Completed();
            }
            await api.CreateAndLabelAsync(context.Execution.WorkflowInstanceId, context.Execution.OperationId.Value,
                context.ResourceLease!.ProtectionToken, HoldBeforeLabellingAsync, token);
            return new StepResult.Completed();
        }

        private static async Task HoldBeforeLabellingAsync(CancellationToken token)
        {
            Console.WriteLine("DAG_RESTART_CUT phase=companion-label-cut");
            await Console.Out.FlushAsync(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
    }
}
