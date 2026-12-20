using System.Collections.Concurrent;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;

namespace OrcaCore.Dag.ProcessProbe;

internal static class DagResourceBudgetScenario
{
    private const string Holder = "holder";
    private const string Queued = "queued";
    private const string Spare = "spare";
    private const string ParentWait = "holder-parent";
    private static readonly ResourcePoolName Primary = ResourcePoolName.Create("primary-budget");
    private static readonly ResourcePoolName Secondary = ResourcePoolName.Create("secondary-budget");
    private static readonly WorkflowEventContract<TerminalReport> Report =
        WorkflowEventContract<TerminalReport>.Create(EventName.Create("budget-job-terminal"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract Parent =
        WorkflowEventContract.Create(EventName.Create("budget-parent-return"), EventContractVersion.Initial);

    internal static async Task RunAsync(string provider, string connection, string schema, CancellationToken token)
    {
        var jobPlan = Workflow.Durable<JobState>(DefinitionId.Parse("fae48e39-231b-4161-934c-4b78119620c3"), DefinitionVersion.Initial)
            .Init<string>(key => new JobState(key, null, null))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Primary), ResourceLeaseRequirement.Require(Secondary)),
                lease => lease.Then<Submit>().WithStepTimeout(TimeSpan.FromMinutes(2))
                    .Wait(Report, state => CorrelationId.Create(state.Value.Uid!)).Then<Validate>())
            .Then<AssertReleased>()
            .If(state => state.Value.Key == Holder, after => after.Wait(Parent, _ => CorrelationId.Create(ParentWait)))
            .End(state => state.Value.Key).Build();
        var pass = Workflow.Durable<string>(DefinitionId.Parse("4428b636-8451-44bf-ba9b-616aec5699b9"), DefinitionVersion.Initial)
            .Init<string>(value => value).End(state => state.Value).Build();
        var holderParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("3262a5cb-00a7-4ddf-b22d-ea6c2d65ce9c"), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create(Holder), jobPlan.Reference).MapInput(_ => Holder);
        graph.Node(DagNodeId.Create(Queued), jobPlan.Reference).MapInput(_ =>
        {
            // Let the first child park with its tickets before the second request enters governance.
            holderParked.Task.WaitAsync(token).GetAwaiter().GetResult();
            return Queued;
        });
        var spare = graph.Node(DagNodeId.Create(Spare), pass.Reference).MapInput(_ => Spare);
        var plan = graph.Build();
        var jobs = new FakeJobs();
        var waitQueued = new TaskCompletionSource<WorkflowResourcePoolQueuedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        IHost NewHost(bool seed) => Host.CreateDefaultBuilder().ConfigureLogging(log => log.ClearProviders()).ConfigureServices(services =>
        {
            if (provider == "postgres") services.AddOrcaCorePostgreSqlDurableProvider(new(connection, schema));
            else services.AddOrcaCoreSqlServerDurableProvider(new(connection, schema));
            var descriptor = services.Single(service => service.ServiceType == typeof(IWorkflowEventStore));
            services.AddSingleton(sp => new DagDiamondEventProbe(
                (IWorkflowEventStore)descriptor.ImplementationFactory!(sp), sp.GetRequiredService<IWorkflowInboxStore>())
            {
                AfterCommit = batch =>
                {
                    if (seed && batch.Events.OfType<WorkflowResourcePoolQueuedEvent>().SingleOrDefault() is { } queued)
                        waitQueued.TrySetResult(queued);
                }
            });
            services.AddSingleton<IWorkflowEventStore>(sp => sp.GetRequiredService<DagDiamondEventProbe>());
            services.AddSingleton(jobs);
            services.AddTransient<Submit>();
            services.AddTransient<Validate>();
            services.AddTransient<AssertReleased>();
            services.AddOrcaCoreEventReader(Parent).AddOrcaCoreEventReader(Report);
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 3, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = ResourceGovernancePartitionId.Create("dag-resource-budget"),
                    Pools = [
                        DurableResourcePoolDefinition.Create(Primary, 1, TimeSpan.FromHours(1)),
                        DurableResourcePoolDefinition.Create(Secondary, 2, TimeSpan.FromHours(1))
                    ]
                }
            }).AddWorkflow(jobPlan).AddWorkflow(pass);
            services.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        }).Build();

        DagRunId runId;
        ParkedChild holderWait;
        WorkflowResourcePoolQueuedEvent queue;
        using (var original = NewHost(seed: true))
        {
            await original.StartAsync(token);
            var definition = original.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            var run = (await definition.StartOrGetAsync(7, StartIdempotencyKey.Create("dag-resource-budget"), token)).GetHandleOrThrow();
            runId = run.RunId;
            try
            {
                var probe = original.Services.GetRequiredService<DagDiamondEventProbe>();
                holderWait = await probe.WaitRegisteredAsync(FakeJobs.Uid(Holder), token);
                holderParked.TrySetResult();
                queue = await waitQueued.Task.WaitAsync(token);
                await AssertQueuedAsync(run, original.Services, jobs, holderWait, queue, token);
            }
            finally { holderParked.TrySetResult(); }
            await original.StopAsync(token);
        }

        using var replacement = NewHost(seed: false);
        var registry = replacement.Services.GetRequiredService<IDagDefinitionRegistry>();
        var reopened = await registry.Register(plan).GetHandleOrThrow().GetRunAsync(runId, token);
        await AssertQueuedAsync(reopened, replacement.Services, jobs, holderWait, queue, token);
        await replacement.StartAsync(token);
        var ingress = replacement.Services.GetRequiredService<IWorkflowEventIngress>();
        var observations = replacement.Services.GetRequiredService<DagDiamondEventProbe>();
        await PublishReportAsync(ingress, jobs.Complete(Holder), holderWait, token);

        var parentWait = await observations.WaitRegisteredAsync(ParentWait, token);
        var requestedWait = await observations.WaitRegisteredAsync(FakeJobs.Uid(Queued), token);
        parentWait.InstanceId.Should().Be(holderWait.InstanceId);
        requestedWait.InstanceId.Should().Be(queue.InstanceId);
        AssertBothSlotsOccupied(await reopened.GetSnapshotAsync(token), holderWait.InstanceId, queue.InstanceId);
        jobs.Submissions.Should().Be(2);
        var pools = replacement.Services.GetRequiredService<IResourcePoolStore>();
        (await OwnTicketsAsync(pools, parentWait.InstanceId, token)).Should().BeEmpty();
        (await OwnTicketsAsync(pools, requestedWait.InstanceId, token)).Should().BeEquivalentTo(jobs.Require(Queued).Tickets);

        var allowParent = WorkflowInboundEvent.Create(Parent, EventId.Create("budget-parent-return"), parentWait.CorrelationId,
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(parentWait.InstanceId));
        (await ingress.AcceptAsync(allowParent, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
        await observations.JoinedAsync(runId.Value, 2, token);
        var spareCompleted = await reopened.GetSnapshotAsync(token);
        spareCompleted.Nodes.Select(node => node.Status)
            .Should().Equal(DagNodeStatus.Succeeded, DagNodeStatus.Running, DagNodeStatus.Succeeded);
        (await reopened.GetOutputAsync(spare, token)).Should().Be(new DagNodeOutputResult<string>.Available(Spare));
        (await OwnTicketsAsync(pools, requestedWait.InstanceId, token)).Should().BeEquivalentTo(jobs.Require(Queued).Tickets);
        await PublishReportAsync(ingress, jobs.Complete(Queued), requestedWait, token);
        (await reopened.WaitForTerminalAsync(token)).Status.Should().Be(DagRunStatus.Succeeded);
        var events = replacement.Services.GetRequiredService<IWorkflowEventStore>();
        var journal = await events.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(runId.Value), StreamVersion.Empty, token);
        DagRunRecordV1 Join(int ordinal) => journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.ChildJoined &&
            record.ChangedNodes.Any(node => node.Ordinal == ordinal && node.State == DagNodeStateV1.Succeeded)).Subject;
        var spareAdmission = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.InputAdmitted &&
            record.ChangedNodes.Any(node => node.Ordinal == 2 && node.State == DagNodeStateV1.StartAuthorized)).Subject;
        spareAdmission.StreamVersion.Value.Should().BeGreaterThan(Join(0).StreamVersion.Value);
        Join(2).StreamVersion.Value.Should().BeLessThan(Join(1).StreamVersion.Value);
        (await ReadPoolsAsync(pools, token)).Should().OnlyContain(pool => pool.HeldTickets.Count == 0 && pool.QueuedWaiters.Count == 0);
        await replacement.StopAsync(token);
    }

    private static void AssertBothSlotsOccupied(DagRunSnapshot snapshot, InstanceId holder, InstanceId queued)
    {
        snapshot.Nodes.Select(node => node.Status).Should().Equal(DagNodeStatus.Running, DagNodeStatus.Running, DagNodeStatus.Ready);
        snapshot.Nodes[0].ChildInstanceId.Should().Be(holder);
        snapshot.Nodes[1].ChildInstanceId.Should().Be(queued);
        snapshot.Nodes[2].ChildInstanceId.Should().BeNull();
        snapshot.Nodes[2].MappedInputFingerprint.Should().BeNull();
    }

    private static async Task AssertQueuedAsync(DagRunHandle run, IServiceProvider services, FakeJobs jobs,
        ParkedChild holder, WorkflowResourcePoolQueuedEvent queue, CancellationToken token)
    {
        AssertBothSlotsOccupied(await run.GetSnapshotAsync(token), holder.InstanceId, queue.InstanceId);
        jobs.Submissions.Should().Be(1);
        var projections = services.GetRequiredService<IWorkflowProjectionStore>();
        var held = (await projections.GetAsync(holder.InstanceId, token)).Value;
        held.ActiveWaits.Should().ContainSingle().Which.WaitId.Should().Be(holder.WaitId);
        var pools = services.GetRequiredService<IResourcePoolStore>();
        var state = await ReadPoolsAsync(pools, token);
        state.SelectMany(pool => pool.HeldTickets).Should().BeEquivalentTo(jobs.Require(Holder).Tickets);
        state[1].HeldTickets.Sum(ticket => ticket.Count).Should().BeLessThan(state[1].Capacity);
        var waiter = state[0].QueuedWaiters.Should().ContainSingle().Subject;
        waiter.HolderInstanceId.Should().Be(queue.InstanceId);
        waiter.HolderKey.Should().Be(queue.HolderKey);
        waiter.Requirements.Should().BeEquivalentTo(queue.Requirements);
        waiter.Requirements.Select(req => req.PoolName).Should().BeEquivalentTo([Primary.Value, Secondary.Value]);
    }

    private static async Task<ResourcePoolSnapshot[]> ReadPoolsAsync(IResourcePoolStore pools, CancellationToken token) =>
        [(await pools.GetPoolAsync(Primary.Value, token)).Value, (await pools.GetPoolAsync(Secondary.Value, token)).Value];

    private static async Task<ResourcePoolTicket[]> OwnTicketsAsync(IResourcePoolStore pools, InstanceId owner, CancellationToken token) =>
        (await ReadPoolsAsync(pools, token)).SelectMany(pool => pool.HeldTickets).Where(ticket => ticket.HolderInstanceId.Equals(owner)).ToArray();

    private static async Task PublishReportAsync(IWorkflowEventIngress ingress, Job job, ParkedChild parked, CancellationToken token)
    {
        parked.InstanceId.Should().Be(job.Instance);
        var evt = WorkflowInboundEvent<TerminalReport>.Create(Report, EventId.Create($"terminal-{job.Uid}"), parked.CorrelationId,
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(job.Instance), new(job.Uid, job.Operation, job.Protection, job.Terminal));
        (await ingress.AcceptAsync(evt, token)).Should().BeOfType<WorkflowEventAcceptanceResult.Accepted>();
    }

    public sealed record JobState(string Key, string? Uid, string? Operation);
    public sealed record TerminalReport(string Uid, string Operation, string Protection, bool Terminal);
    private sealed record Job(string Uid, string Operation, string Protection, InstanceId Instance, ResourcePoolTicket[] Tickets,
        bool Terminal = false);

    private sealed class FakeJobs
    {
        private readonly ConcurrentDictionary<string, Job> jobs = new(StringComparer.Ordinal);
        internal int Submissions => jobs.Count;
        internal static string Uid(string key) => $"job-{key}";
        internal Job Require(string key) => jobs[key];
        internal void Create(string key, Job job) => jobs.TryAdd(key, job).Should().BeTrue("each child submits only once");
        internal Job Complete(string key) => jobs.AddOrUpdate(key, _ => throw new InvalidOperationException("Job is missing."),
            (_, job) => job with { Terminal = true });
    }

    private sealed class Submit(FakeJobs jobs, IWorkflowEventStore journal, IResourcePoolStore pools) : IStep<JobState>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken cancellationToken)
        {
            var instance = context.Execution.WorkflowInstanceId;
            var history = await journal.LoadTailAsync(new(instance), StreamVersion.Empty, cancellationToken);
            var grant = history.OfType<WorkflowResourcePoolAcquiredEvent>().Should().ContainSingle().Subject;
            grant.Tickets.Select(ticket => ticket.PoolName).Should().BeEquivalentTo([Primary.Value, Secondary.Value]);
            grant.Tickets.Should().OnlyContain(ticket => ticket.Count == 1);
            var live = await OwnTicketsAsync(pools, instance, cancellationToken);
            live.Should().BeEquivalentTo(grant.Tickets);
            var uid = FakeJobs.Uid(context.State.Key);
            var operation = context.Execution.OperationId.Value;
            jobs.Create(context.State.Key, new(uid, operation, context.ResourceLease!.ProtectionToken.Value, instance, live));
            context.ReplaceState(context.State with { Uid = uid, Operation = operation });
            return new StepResult.Completed();
        }
    }

    private sealed class Validate(FakeJobs jobs, IResourcePoolStore pools) : IStep<JobState>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken cancellationToken)
        {
            var job = jobs.Require(context.State.Key);
            var report = context.ResumedEvent!.GetPayload(Report);
            report.Should().Be(new TerminalReport(job.Uid, job.Operation, context.ResourceLease!.ProtectionToken.Value, true));
            report.Operation.Should().Be(context.State.Operation);
            report.Uid.Should().Be(context.State.Uid);
            report.Protection.Should().Be(job.Protection);
            job.Terminal.Should().BeTrue();
            (await OwnTicketsAsync(pools, job.Instance, cancellationToken)).Should().BeEquivalentTo(job.Tickets);
            return new StepResult.Completed();
        }
    }

    private sealed class AssertReleased(FakeJobs jobs, IWorkflowEventStore journal, IResourcePoolStore pools) : IStep<JobState>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<JobState> context, CancellationToken cancellationToken)
        {
            context.ResourceLease.Should().BeNull();
            var job = jobs.Require(context.State.Key);
            var history = await journal.LoadTailAsync(new(job.Instance), StreamVersion.Empty, cancellationToken);
            var release = history.OfType<WorkflowResourcePoolReleasedEvent>().Should().ContainSingle().Subject;
            release.Tickets.Should().BeEquivalentTo(job.Tickets);
            (await OwnTicketsAsync(pools, job.Instance, cancellationToken)).Should().BeEmpty();
            return new StepResult.Completed();
        }
    }
}
