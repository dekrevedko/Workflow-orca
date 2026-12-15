using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Dag.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

internal sealed class PilotRuntime : IAsyncDisposable
{
    internal static readonly ResourcePoolName Pool = ResourcePoolName.Create("v1-hot-pool");
    internal static readonly WorkflowEventContract<int> Release =
        WorkflowEventContract<int>.Create(EventName.Create("v1.release"), EventContractVersion.Initial);
    internal static readonly WorkflowEventContract<Output> Published =
        WorkflowEventContract<Output>.Create(EventName.Create("v1.completed"), EventContractVersion.Initial);

    private readonly ServiceProvider services;
    private readonly ReadCounter reads = new();

    internal PilotRuntime(string connection, string schema, EffectSink sink)
    {
        var guarded = Workflow.Durable<State>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199200001"), DefinitionVersion.Initial)
            .Init<int>(n => new State(n, 0, 0, ""))
            .CompleteWithin(TimeSpan.FromMinutes(5))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), lease => lease
                .Then<Enter>().Wait(Release, s => Correlation(s.Value.Number)).Then<Resume>())
            .End(s => Result(s.Value)).Build();
        var publishing = Workflow.Durable<Output>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199200002"), DefinitionVersion.Initial)
            .Init<Output>(v => v)
            .Publish(Published, s => Correlation(s.Value.Number), s => s.Value)
            .End(s => s.Value).Build();
        var ordinary = Workflow.Durable<State>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199200003"), DefinitionVersion.Initial)
            .Init<int>(n => new State(n, 0, 0, ""))
            .CompleteWithin(TimeSpan.FromMinutes(5))
            .Wait(Release, s => Correlation(s.Value.Number))
            .Then<Resume>()
            .Publish(Published, s => Correlation(s.Value.Number), s => Result(s.Value))
            .End(s => Result(s.Value)).Build();

        var registrations = new ServiceCollection();
        registrations.AddLogging(b => b.AddProvider(new GovernanceLog()));
        registrations.AddSingleton<IWorkflowEventDispatcher>(sink);
        registrations.AddSingleton<IMessageDispatcher, LifecycleAcknowledgement>();
        registrations.AddTransient<Enter>();
        registrations.AddTransient<Resume>();
        registrations.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(connection, schema));
        registrations.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("v1-pilot"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 2, TimeSpan.FromMinutes(10))]
            }
        }).AddWorkflow(guarded).AddWorkflow(publishing).AddWorkflow(ordinary);
        registrations.AddOrcaCoreDag(new DagHostOptions { MaxConcurrentNodes = 2 });
        var projection = registrations.Single(s => s.ServiceType == typeof(IWorkflowProjectionStore));
        registrations.Replace(ServiceDescriptor.Singleton<IWorkflowProjectionStore>(provider =>
            new CountedProjection((IWorkflowProjectionStore)projection.ImplementationFactory!(provider), reads)));
        services = registrations.BuildServiceProvider();

        var graph = OrcaCore.Dag.Dag.Define<int>(DefinitionId.Parse("4ca670a2-fb1b-4d7c-900a-011199200004"), DefinitionVersion.Initial);
        var protectedNode = graph.Node(DagNodeId.Create("protected"), guarded.Reference).MapInput(c => c.RunInput);
        LastNode = graph.Node(DagNodeId.Create("publish"), publishing.Reference)
            .DependsOn(protectedNode).MapInput(c => c.OutputOf(protectedNode));
        Dag = services.GetRequiredService<IDagDefinitionRegistry>().Register(graph.Build()).GetHandleOrThrow();
        var registry = services.GetRequiredService<IWorkflowDefinitionRegistry>();
        Guarded = registry.GetRequiredHandle(guarded.Reference);
        Ordinary = registry.GetRequiredHandle(ordinary.Reference);
    }

    internal DagDefinitionHandle<int> Dag { get; }
    internal DagNodeRef<Output> LastNode { get; }
    internal DurableDefinitionHandle<int, Output> Guarded { get; }
    internal DurableDefinitionHandle<int, Output> Ordinary { get; }
    internal IDurableResourcePoolManagement Pools => services.GetRequiredService<IDurableResourcePoolManagement>();
    internal IDurableResourceLeaseRecovery Recovery => services.GetRequiredService<IDurableResourceLeaseRecovery>();
    internal IDurableResourceLeaseDiagnostics Leases => services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
    internal IWorkflowOperationalStore Operations => services.GetRequiredService<IWorkflowOperationalStore>();

    internal static CorrelationId Correlation(int n) => CorrelationId.Create($"v1-{n}");
    internal static StartIdempotencyKey Key(int n) => StartIdempotencyKey.Create($"v1-{n}");
    internal static Output Result(State state) => new(state.Number, state.Number + 2, state.EnteredPid, state.ResumedPid);

    internal async Task<Observation> ObserveOutputAsync(WorkflowInstanceHandle<Output> workflow, CancellationToken token)
    {
        var sample = new ReadCounter.Sample();
        reads.Current.Value = sample;
        try
        {
            var value = await workflow.WaitForOutputAsync(token);
            return new Observation(value, workflow.InstanceId.Value.ToString(), Stopwatch.GetTimestamp(), sample.Reads);
        }
        finally { reads.Current.Value = null; }
    }

    internal async Task<Observation> ObserveDagAsync(string id, CancellationToken token)
    {
        var handle = await Dag.GetRunAsync(DagRunId.Parse(id), token);
        var settled = await handle.WaitForTerminalAsync(token);
        Pilot.Require(settled.Status == DagRunStatus.Succeeded && settled.Nodes.Count == 2 &&
            settled.Nodes.All(node => node.Status == DagNodeStatus.Succeeded && node.ChildInstanceId is not null),
            $"DAG {id} failed: {settled.Status} [{string.Join(',', settled.Nodes.Select(n => n.Failure?.Code ?? n.Status.ToString()))}].");
        var result = await handle.GetOutputAsync(LastNode, token);
        if (result is not DagNodeOutputResult<Output>.Available available)
            throw new InvalidOperationException($"The DAG {id} did not produce a typed result.");
        return new Observation(available.Output, settled.Nodes[1].ChildInstanceId!.Value.ToString(), Stopwatch.GetTimestamp(), 0,
            settled.Nodes[0].ChildInstanceId!.Value.ToString());
    }

    internal async Task RunWorkerAsync(CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var started = new Stack<IHostedService>();
        Task<Observation>[] watches = [];
        try
        {
            foreach (var service in services.GetServices<IHostedService>())
            {
                await service.StartAsync(lifetime.Token);
                started.Push(service);
            }
            Console.WriteLine($"READY {Environment.ProcessId}");
            while (await Console.In.ReadLineAsync(lifetime.Token) is { } command && command != "stop")
            {
                if (command.StartsWith("watch ", StringComparison.Ordinal) && watches.Length == 0)
                {
                    string[] ids = command[6..].Split(',');
                    Pilot.Require(ids.Length is > 0 and <= 6 && ids.Distinct().Count() == ids.Length, "Invalid watch group.");
                    watches = ids.Select(id => ObserveDagAsync(id, lifetime.Token)).ToArray();
                    Console.WriteLine("WATCHING");
                }
                else if (command.Split(' ') is ["confirm", var id, var key] && int.TryParse(id, out var number))
                {
                    // Promotion hints are local to the committing host. Run the confirmation
                    // on a live worker whose continuation pump can adopt the next grant.
                    var lease = LeaseProtectionToken.Parse(key);
                    var proof = StopConfirmationId.Create($"pilot-stop-{number}");
                    Pilot.Require(PilotFence.IsSealed(key), "Missing stop proof.");
                    var result = await Recovery.ConfirmProtectedWorkStoppedAsync(lease, proof, token);
                    Pilot.Require(result == ProtectedWorkStopConfirmationStatus.Released &&
                        await Recovery.ConfirmProtectedWorkStoppedAsync(lease, proof, token) ==
                            ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, "Confirmation or replay failed.");
                    Console.WriteLine($"CONFIRMED {number}");
                }
                else if (command == "collect" && watches.Length != 0)
                {
                    var observations = await Task.WhenAll(watches);
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(observations));
                    watches = [];
                }
                else throw new InvalidOperationException("Invalid worker command.");
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await ((Task)Task.WhenAll(watches)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            foreach (var service in started)
                await service.StopAsync(stop.Token);
        }
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();
}

internal sealed record State(int Number, int EnteredPid, int ResumedPid, string Token);
internal sealed record Output(int Number, int Value, int EnteredPid, int ResumedPid);
internal sealed record Observation(Output Output, string Origin, long Timestamp, int ProjectionReads, string? GuardedChild = null);

// The pilot consumes lifecycle records without producing a business effect. Its typed
// Publish records use the separate dispatcher and the durable sink.
internal sealed class LifecycleAcknowledgement : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
        Task.FromResult(record.Kind == "workflow-lifecycle-v1" ? DispatchResult.Success : DispatchResult.PermanentFailure);
}

internal sealed class Enter : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        Pilot.Require(context.State.EnteredPid == 0 && context.ResourceLease is not null, "Protected step re-entered or lost its lease.");
        var key = context.ResourceLease!.ProtectionToken.Value;
        return ValueTask.FromResult(PilotFence.Execute(key, () =>
        {
            context.ReplaceState(context.State with { EnteredPid = Environment.ProcessId, Token = key });
            return new StepResult.Completed();
        }));
    }
}

internal sealed class Resume : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        var current = context.State;
        Pilot.Require(current.ResumedPid == 0 && context.ResumedEvent?.GetPayload(PilotRuntime.Release) == current.Number &&
            (current.EnteredPid == 0 ? context.ResourceLease is null : context.ResourceLease?.ProtectionToken.Value == current.Token),
            "Resume did not observe the exact typed input and lease.");
        StepResult Complete()
        {
            context.ReplaceState(current with { ResumedPid = Environment.ProcessId });
            return new StepResult.Completed();
        }
        return ValueTask.FromResult(current.EnteredPid == 0 ? Complete() : PilotFence.Execute(current.Token, Complete));
    }
}

internal sealed class ReadCounter
{
    internal sealed class Sample { internal int Reads; }
    internal readonly AsyncLocal<Sample?> Current = new();
}

internal sealed class CountedProjection(IWorkflowProjectionStore inner, ReadCounter counter) : IWorkflowProjectionStore
{
    public Task ApplyAsync(IReadOnlyList<ProjectionWrite> operations, CancellationToken token) => inner.ApplyAsync(operations, token);
    public Task<Option<WorkflowProjectionSnapshot>> GetAsync(InstanceId id, CancellationToken token)
    {
        if (counter.Current.Value is { } sample) Interlocked.Increment(ref sample.Reads);
        return inner.GetAsync(id, token);
    }
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? id,
        EventName name, CorrelationId correlation, CancellationToken token) => inner.FindActiveWaitsAsync(id, name, correlation, token);
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> FindActiveWaitsAsync(DefinitionId? id,
        EventName name, EventContractVersion version, CorrelationId correlation, CancellationToken token) =>
        inner.FindActiveWaitsAsync(id, name, version, correlation, token);
    public Task<IReadOnlyList<WorkflowProjectionSnapshot>> ListLeaseRecoveryCandidatesAsync(CancellationToken token) =>
        inner.ListLeaseRecoveryCandidatesAsync(token);
}

internal sealed class GovernanceLog : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new Observer();
    public void Dispose() { }

    private sealed class Observer : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
        {
            for (var error = exception; error is not null; error = error.InnerException)
            {
                if (!error.Message.Contains("could not serialize after repeated conflicts", StringComparison.Ordinal)) continue;
                Console.Error.WriteLine("PILOT GOVERNANCE RETRY EXHAUSTED");
                break;
            }
        }
    }
}
