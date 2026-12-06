using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;

internal sealed class PilotRuntime : IAsyncDisposable
{
    internal static readonly ResourcePoolName Pool = ResourcePoolName.Create("scarce");
    internal static readonly WorkflowEventContract<int> Release =
        WorkflowEventContract<int>.Create(EventName.Create("pilot.release"), EventContractVersion.Initial);

    private readonly ServiceProvider services;

    internal PilotRuntime(string connection, string schema)
    {
        var protectedStep = Workflow.Durable<PilotState>(
                DefinitionId.Parse("723bbec4-769a-492f-941d-776460aad221"), DefinitionVersion.Initial)
            .Init<int>(number => new PilotState(number, 0, 0, ""))
            .CompleteWithin(TimeSpan.FromMinutes(3))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), scope => scope
                .Then<EnterLease>()
                .Wait(Release, state => Correlation(state.Value.Number))
                .Then<ResumeLease>())
            .End(state => new PilotOutput(state.Value.Number + 1, state.Value.EnteredPid, state.Value.ResumedPid))
            .Build();
        var dependent = Workflow.Durable<PilotOutput>(
                DefinitionId.Parse("723bbec4-769a-492f-941d-776460aad222"), DefinitionVersion.Initial)
            .Init<PilotOutput>(output => output)
            .End(state => state.Value with { Number = state.Value.Number + 1 })
            .Build();

        var definitions = new ServiceCollection();
        definitions.AddTransient<EnterLease>();
        definitions.AddTransient<ResumeLease>();
        definitions.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, schema));
        definitions.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("preview4-pilot"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromMinutes(5))]
            }
        }).AddWorkflow(protectedStep).AddWorkflow(dependent);
        definitions.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });

        var graph = Dag.Define<int>(
            DefinitionId.Parse("723bbec4-769a-492f-941d-776460aad223"), DefinitionVersion.Initial);
        Protected = graph.Node(DagNodeId.Create("protected"), protectedStep.Reference)
            .MapInput(context => context.RunInput);
        Dependent = graph.Node(DagNodeId.Create("dependent"), dependent.Reference)
            .DependsOn(Protected).MapInput(context => context.OutputOf(Protected));

        services = definitions.BuildServiceProvider();
        DagDefinition = services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        WorkflowDefinition = services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(protectedStep.Reference);
    }

    internal DagNodeRef<PilotOutput> Protected { get; }
    internal DagNodeRef<PilotOutput> Dependent { get; }
    internal DagDefinitionHandle<int> DagDefinition { get; }
    internal DurableDefinitionHandle<int, PilotOutput> WorkflowDefinition { get; }
    internal IDurableResourcePoolManagement Pools => services.GetRequiredService<IDurableResourcePoolManagement>();
    internal IDurableResourceLeaseDiagnostics Leases => services.GetRequiredService<IDurableResourceLeaseDiagnostics>();

    internal async Task RunWorkerAsync(CancellationToken token)
    {
        var started = new Stack<IHostedService>();
        try
        {
            foreach (var service in services.GetServices<IHostedService>())
            {
                await service.StartAsync(token);
                started.Push(service);
            }

            Console.WriteLine($"PILOT WORKER READY {Environment.ProcessId}");
            await Console.In.ReadLineAsync(token);
        }
        finally
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            foreach (var service in started)
                await service.StopAsync(stop.Token);
        }
    }

    internal static CorrelationId Correlation(int number) => CorrelationId.Create($"pilot-{number}");

    public ValueTask DisposeAsync() => services.DisposeAsync();
}

internal sealed record PilotState(int Number, int EnteredPid, int ResumedPid, string ProtectionToken);
internal sealed record PilotOutput(int Number, int EnteredPid, int ResumedPid);

internal sealed class EnterLease : IStep<PilotState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<PilotState> context, CancellationToken token)
    {
        var lease = context.ResourceLease ?? throw new InvalidOperationException("Enter lacks lease protection.");
        if (context.State.EnteredPid != 0)
            throw new InvalidOperationException("Enter already committed.");
        context.ReplaceState(context.State with
        {
            EnteredPid = Environment.ProcessId,
            ProtectionToken = lease.ProtectionToken.Value
        });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class ResumeLease : IStep<PilotState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<PilotState> context, CancellationToken token)
    {
        if (context.State.EnteredPid == 0 || context.State.ResumedPid != 0 ||
            context.ResourceLease?.ProtectionToken.Value != context.State.ProtectionToken ||
            context.ResumedEvent?.GetPayload(PilotRuntime.Release) != context.State.Number)
            throw new InvalidOperationException("Resume lost its committed state, protected lease, or routed event.");
        context.ReplaceState(context.State with { ResumedPid = Environment.ProcessId });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
