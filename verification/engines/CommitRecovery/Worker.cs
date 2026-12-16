using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Execution;
using System.Reflection;
using System.Runtime.ExceptionServices;

namespace CommitRecovery;

internal sealed record Attempt(int Visit, string Operation, int Number);

internal sealed class State
{
    public int Value { get; set; }
}

internal sealed class Advance(List<Attempt> attempts) : IStep<State>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        int visit = context.State.Value switch { 0 => 1, 1 => 2, 12 => 3, _ => throw new InvalidDataException("Invalid checkpoint state") };
        attempts.Add(new(visit, context.Execution.OperationId.ToString(), context.Execution.AttemptNumber));
        context.State.Value = 10 * context.State.Value + visit;
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

// Forward the entire event store interface, intercepting only workflow commits.
internal class CommitProbe : DispatchProxy
{
    internal IWorkflowEventStore Store = null!;
    internal Func<ProviderCommitBatch, CancellationToken, Task<Result<AppendEventsResult>>> Append = null!;

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == nameof(IWorkflowEventStore.AppendAsync))
            return Append((ProviderCommitBatch)args![0]!, (CancellationToken)args[1]!);
        try { return method.Invoke(Store, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(error.InnerException).Throw();
            throw;
        }
    }
}

internal sealed class Worker : IDisposable
{
    private readonly ServiceProvider services;
    private readonly DurableWorkflowRuntime engine;
    private static readonly DefinitionId Definition = DefinitionId.Parse("92b2d4fe-40d1-4477-8db6-e592b9830f40");
    internal List<Attempt> Attempts { get; } = [];
    internal Func<ProviderCommitBatch, bool, CancellationToken, Task>? Boundary { get; init; }
    internal Func<Task>? OnConflict { get; init; }
    internal List<Write> Writes { get; init; } = [];

    internal Worker(IWorkflowEventStore store)
    {
        var proxy = DispatchProxy.Create<IWorkflowEventStore, CommitProbe>();
        var probe = (CommitProbe)proxy;
        probe.Store = store;
        probe.Append = async (batch, token) =>
        {
            if (Boundary != null) await Boundary(batch, false, token);
            var result = await store.AppendAsync(batch, token);
            if (batch.ExpectedVersion.Value != 0)
            {
                if (result.IsFailure && result.Error is not OrcaCore.Abstractions.Errors.WorkflowConcurrencyException)
                    throw result.Error;
                Writes.Add(Write.From(batch, result.IsSuccess ? 1 : 0));
            }
            if (result.IsFailure && OnConflict != null) await OnConflict();
            if (Boundary != null && result.IsSuccess) await Boundary(batch, true, token);
            return result;
        };
        services = new ServiceCollection().AddSingleton(Attempts).AddTransient<Advance>().BuildServiceProvider();
        engine = new DurableWorkflowRuntime(new DurableCommandProcessor(proxy),
            new DurableDefinitionRegistry(services), TimeProvider.System);
        var definition = Workflow.Durable<State>(Definition, DefinitionVersion.Initial)
            .Init<int>(n => new State { Value = n })
            .Then<Advance>().Then<Advance>().Then<Advance>()
            .End(WorkflowOutcomeName.Create("finished")).Build();
        engine.RegisterDefinition(definition);
    }

    internal async Task<InstanceId> StartAsync(CancellationToken token) =>
        (await engine.StartOrGetAsync<int, State>(Guid.NewGuid().ToString("N"), Definition,
            DefinitionVersion.Initial, 0, token)).InstanceId;

    internal async Task DriveAsync(InstanceId id, CancellationToken token) => await engine.DriveAsync(id, token);
    public void Dispose() => services.Dispose();
}
