using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class CompanionTerminalReportTests
{
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("ticketed-work");
    private static readonly WorkflowEventContract<Report> Status =
        WorkflowEventContract<Report>.Create(EventName.Create("status"), EventContractVersion.Initial);

    [Fact(Explicit = true)]
    [Trait("Disposition", "ExpectedRed")]
    public async Task CompletedReport_ContinuesUnderOriginalLease()
    {
        var ct = TestContext.Current.CancellationToken;
        var observed = new Observed();
        var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(key => new State(key))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), body => body
                .Then<Submit>()
                .Wait(Status, state => CorrelationId.Create(state.Value.Key))
                .Then<Validate>())
            .End(state => state.Value.Key)
            .Build();
        var registrations = new ServiceCollection();
        registrations.AddSingleton(observed);
        registrations.AddTransient<Submit>();
        registrations.AddTransient<Validate>();
        registrations.AddOrcaCoreInMemoryDurableProvider();
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("ticketed-status"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        await using var services = registrations.BuildServiceProvider();
        var facade = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var first = (await facade.StartOrGetAsync("first", StartIdempotencyKey.Create("first"), ct)).GetHandleOrThrow();
        var runtime = services.GetRequiredService<DurableWorkflowRuntime>();

        // Drive actual provider-backed execution segments without scheduler timing.
        for (var i = 0; i < 12 && (await first.GetSnapshotAsync(ct)).ActiveWaits.Count == 0; i++)
        {
            await runtime.DriveAsync(first.InstanceId, ct);
        }

        var wait = Assert.Single((await first.GetSnapshotAsync(ct)).ActiveWaits);
        Assert.Equal(CorrelationId.Create("first"), wait.CorrelationId);
        var pools = services.GetRequiredService<IResourcePoolStore>();
        var original = Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets);
        Assert.Equal(first.InstanceId, original.HolderInstanceId);
        Assert.NotNull(observed.Operation);
        Assert.NotNull(observed.Token);
        var eventId = EventId.Create("report");
        var message = WorkflowInboundEvent<Report>.Create(
            Status, eventId, wait.CorrelationId, null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Direct(first.InstanceId),
            new Report("item-1", observed.Operation, observed.Token, IsTerminal: true));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await ingress.AcceptAsync(message, ct));
        var store = services.GetRequiredService<IWorkflowEventStore>();
        var matched = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
        Assert.Equal(eventId, Assert.Single(matched.OfType<WorkflowWaitMatchedEvent>()).MatchedEventId);

        for (var i = 0; i < 12 && !observed.Validated; i++)
        {
            await runtime.DriveAsync(first.InstanceId, ct);
            var events = await store.LoadTailAsync(new WorkflowStreamId(first.InstanceId), StreamVersion.Empty, ct);
            var parked = events.OfType<WorkflowParkedEvent>().SingleOrDefault();
            if (parked is not null)
            {
                Assert.Equal(original, Assert.Single((await pools.GetPoolAsync(Pool.Value, ct)).Value.HeldTickets));
            }

            Assert.True(parked is null,
                $"Valid matching report parked before validation: {parked?.ErrorSummary}; " +
                $"original ticket={original.TicketId}, token={observed.Token}");
        }

        Assert.True(observed.Validated, "The accepted report must reach validation under the original lease.");
        for (var i = 0; i < 12; i++)
        {
            var output = await first.GetOutputAsync(ct);
            if (output is WorkflowOutputResult<string>.Available available)
            {
                Assert.Equal("first", available.Output);
                return;
            }

            await runtime.DriveAsync(first.InstanceId, ct);
        }

        Assert.Fail("The validated report must complete with the expected output.");
    }

    public sealed record State(string Key);
    public sealed record Report(string ItemId, string SubmissionKey, string Token, bool IsTerminal);

    public sealed class Observed
    {
        public string? Operation;
        public string? Token;
        public bool Validated;
    }

    public sealed class Submit(Observed observed) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            observed.Operation = context.Execution.OperationId.Value;
            observed.Token = context.ResourceLease!.ProtectionToken.Value;
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public sealed class Validate(Observed observed) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            var report = context.ResumedEvent!.GetPayload(Status);
            Assert.True(report.IsTerminal);
            Assert.Equal("item-1", report.ItemId);
            Assert.Equal(observed.Operation, report.SubmissionKey);
            Assert.Equal(observed.Token, report.Token);
            Assert.Equal(observed.Token, context.ResourceLease!.ProtectionToken.Value);
            observed.Validated = true;
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }
}
