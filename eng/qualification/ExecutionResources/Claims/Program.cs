using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using OrcaCore;
using OrcaCore.Hosting;

if (args is not ([] or ["--fault"])) throw new ArgumentException("Use --fault to interrupt the first evaluation.");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = deadline.Token;
foreach (var cancel in new[] { true, false })
{
    var clock = new FakeTimeProvider();
    var work = new Work();
    var policy = new ExercisePolicy(new ClaimsPriority(), args.Length != 0);
    var fault = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var listener = new MeterListener();
    listener.InstrumentPublished = (instrument, current) =>
    {
        if (instrument.Name == "orca.execution_resource.policy_decisions")
            current.EnableMeasurementEvents(instrument);
    };
    listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
    {
        foreach (var tag in tags)
            if (tag.Key == "outcome" && Equals(tag.Value, "fault")) fault.TrySetResult();
    });
    listener.Start();
    var key = ExecutionResourceName.Create("claims");
    var services = new ServiceCollection().AddSingleton<TimeProvider>(clock).AddSingleton(work);
    services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
    {
        StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
        TransientPools = [],
        ExecutionResources = ExecutionResourceCatalog.Create(resources =>
        {
            var claims = resources.For(key).OnThisHost().MaxConcurrent(4)
                .MaxStarts(cancel ? 4 : 5, TimeSpan.FromMinutes(1));
            claims.ForClass("standard");
            claims.ForClass("urgent");
            claims.WithPolicy("claims-priority", 1, "age-5s-review-1s", policy);
        })
    });
    await using var provider = services.BuildServiceProvider();
    var registry = provider.GetRequiredService<IWorkflowDefinitionRegistry>();
    EphemeralDefinitionHandle<int, int> Bind(string workload) =>
        registry.Register(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Then<Work>().UsingResource(key, workload)
            .End(s => s.Value).Build()).GetHandleOrThrow();
    var standard = Bind("standard");
    var urgent = Bind("urgent");
    using var urgentCaller = CancellationTokenSource.CreateLinkedTokenSource(token);
    async Task<WorkflowInstanceHandle<int>> Start(int id) =>
        (await (id == 5 ? urgent : standard).StartOrGetAsync(id,
            StartIdempotencyKey.Create($"claim-{id}"), id == 5 ? urgentCaller.Token : token)).GetHandleOrThrow();
    var holders = new List<Task<WorkflowInstanceHandle<int>>>();
    try
    {
        for (int id = 1; id <= 3; id++)
        {
            holders.Add(Start(id));
            if (id == 1 && args.Length != 0)
            {
                await fault.Task.WaitAsync(token);
                if (!work.Calls.IsEmpty) throw new InvalidOperationException("Fault entered the step.");
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            await work.Entered.WaitAsync(token);
        }
        var normal = Start(4);
        await policy.Waiting.Task.WaitAsync(token);
        var priority = Start(5);
        await policy.Deferred.Task.WaitAsync(token);
        await policy.UrgentSeen.Task.WaitAsync(token);
        if (cancel)
        {
            urgentCaller.Cancel();
            try
            {
                var current = await priority.WaitAsync(token);
                await current.RequestCancellationAsync(token);
                await current.WaitForSettlementAsync(token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        }
        else
        {
            clock.Advance(TimeSpan.FromMilliseconds(4999));
            if (work.Calls.Count != 3) throw new InvalidOperationException("Standard claim entered early.");
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        if (await (await normal.WaitAsync(token)).WaitForOutputAsync(token) != 4 || work.Calls.Count != 4)
            throw new InvalidOperationException("Standard claim remained parked.");
        work.Release.TrySetResult();
        foreach (var holder in holders) await (await holder.WaitAsync(token)).WaitForOutputAsync(token);
        if (!cancel)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            if (await (await priority.WaitAsync(token)).WaitForOutputAsync(token) != 5) throw new InvalidOperationException("Urgent claim lost.");
        }
        if (!work.Calls.SequenceEqual(Enumerable.Range(1, cancel ? 4 : 5)))
            throw new InvalidOperationException("Unexpected charge or body entry.");
        Console.WriteLine($"Cancel urgent {cancel}, entries {work.Calls.Count}, policy fault {fault.Task.IsCompleted}.");
    }
    finally { work.Release.TrySetResult(); urgentCaller.Cancel(); }
}

// The production rule is pure. The host supplies elapsed time and demand.
sealed class ClaimsPriority : IAdmissionPolicy
{
    public AdmissionDecision Evaluate(AdmissionSnapshot snapshot)
    {
        var remaining = TimeSpan.FromSeconds(5) - snapshot.WaitAge;
        if (snapshot.WorkloadClass == "standard" && snapshot.Demand["urgent"] > 0 &&
            snapshot.FreeSlots == 1 && remaining > TimeSpan.Zero)
            return new AdmissionDecision.WaitForChange(AdmissionChange.Capacity | AdmissionChange.Demand,
                remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1));
        return new AdmissionDecision.Eligible(TimeSpan.FromSeconds(1));
    }
}

// Test-only controls simulate a pending urgent claimant and a single transient fault.
// Neither control acquires a slot or consumes a start.
sealed class ExercisePolicy(ClaimsPriority rule, bool fail) : IAdmissionPolicy
{
    private int inject = fail ? 1 : 0;
    public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Deferred { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource UrgentSeen { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public AdmissionDecision Evaluate(AdmissionSnapshot snapshot)
    {
        if (Interlocked.Exchange(ref inject, 0) == 1) throw new IOException("Simulated policy fault.");
        if (snapshot.FreeSlots == 1 && snapshot.WorkloadClass == "standard" &&
            snapshot.Demand["urgent"] == 0 && !Deferred.Task.IsCompleted)
        {
            Waiting.TrySetResult();
            return new AdmissionDecision.WaitForChange(AdmissionChange.Demand, TimeSpan.FromSeconds(1));
        }
        var result = rule.Evaluate(snapshot);
        if (snapshot.WorkloadClass == "standard" && result is AdmissionDecision.WaitForChange)
            Deferred.TrySetResult();
        if (snapshot.WorkloadClass == "urgent" && snapshot.FreeSlots == 1)
        {
            UrgentSeen.TrySetResult();
            return new AdmissionDecision.WaitForChange(AdmissionChange.Capacity, TimeSpan.FromSeconds(1));
        }
        return result;
    }
}

sealed class Work : IStep<int>
{
    public SemaphoreSlim Entered { get; } = new(0);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ConcurrentQueue<int> Calls { get; } = new();
    public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
    {
        Calls.Enqueue(context.State);
        Entered.Release();
        if (context.State <= 3) await Release.Task.WaitAsync(token);
        return new StepResult.Completed();
    }
}
