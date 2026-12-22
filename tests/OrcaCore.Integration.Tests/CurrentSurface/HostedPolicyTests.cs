using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Provider.Abstractions;
using OrcaCore.Providers.InMemory;

namespace OrcaCore.Integration.Tests.CurrentSurface;

public sealed class HostedPolicyTests
{
    [Fact]
    public Task Issue126_RegisteredWorkersUseFixedClaimAndRecoveryPolicy() =>
        VerifyHostedPolicyAsync(custom: false);

    [Fact]
    public Task Issue126_CustomWorkerPolicyReachesClaimTimerAndSweep() =>
        VerifyHostedPolicyAsync(custom: true);

    private static async Task VerifyHostedPolicyAsync(bool custom)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var continuation = new TaskCompletionSource<OutboxClaimRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timer = new TaskCompletionSource<(int MaxCount, TimeSpan LeaseDuration)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sweep = new TaskCompletionSource<WorkflowOperatorStatisticsRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        Observe<IWorkflowOutboxStore>(builder.Services, request =>
        {
            if (request is [OutboxClaimRequest claim, ..] && claim.KindSelector?.Include?.Contains(OutboxKinds.Continue) == true)
                continuation.TrySetResult(claim);
        });
        Observe<ITimerScheduler>(builder.Services, request =>
        {
            if (request is [int maxCount, TimeSpan duration, CancellationToken]) timer.TrySetResult((maxCount, duration));
        });
        Observe<IWorkflowOperationalStore>(builder.Services, request =>
        {
            if (request is [WorkflowOperatorStatisticsRequest statistics, ..]) sweep.TrySetResult(statistics);
        });
        var invalid = new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 0, StepThrottles = [] },
            ResourcePools = DurableTestHosts.CreateOptions().ResourcePools
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Services.AddOrcaCoreDurableEngine(invalid));
        var defaults = DurableTestHosts.CreateOptions();
        builder.Services.AddOrcaCoreDurableEngine(custom ? new DurableEngineHostOptions
        {
            StructuredExecution = defaults.StructuredExecution,
            ResourcePools = defaults.ResourcePools,
            ContinuationMaxRecordsPerClaim = 6,
            OperatingPolicy = new()
            {
                ContinuationPumpBatchSize = 3,
                ContinuationClaimLeaseDuration = TimeSpan.FromSeconds(31),
                TimerSweepBatchSize = 11,
                TimerClaimLeaseDuration = TimeSpan.FromSeconds(43),
                StuckDetectionThreshold = TimeSpan.FromMinutes(9)
            }
        } : defaults);
        using var host = builder.Build();
        await host.StartAsync(ct);
        try
        {
            var batch = await continuation.Task.WaitAsync(ct);
            var due = await timer.Task.WaitAsync(ct);
            var statistics = await sweep.Task.WaitAsync(ct);
            // AC-677 reserves capacity before a continuation claim. The default
            // eight workers bound that read independently of the timer batch.
            Assert.Equal(custom ? 3 : 8, batch.MaxCount);
            Assert.Equal(custom ? TimeSpan.FromSeconds(31) : TimeSpan.FromMinutes(5), batch.LeaseDuration);
            Assert.Equal(custom ? 11 : 100, due.MaxCount);
            Assert.Equal(custom ? TimeSpan.FromSeconds(43) : TimeSpan.FromMinutes(5), due.LeaseDuration);
            Assert.Equal(TimeSpan.FromMinutes(custom ? 9 : 5), statistics.StuckThreshold);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }

    [Fact]
    public async Task Issue126_EightInstancesCanAdvanceInOnePumpDespiteSmallerPerInstanceLimit()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = limit.Token;
        var ready = WorkflowEventContract<int>.Create(EventName.Create("ready"), EventContractVersion.Initial);
        var barrier = new BarrierStep();
        var builder = Host.CreateEmptyApplicationBuilder(null);
        builder.Services.AddSingleton(barrier);
        builder.Services.AddOrcaCoreInMemoryDurableProvider();
        var flow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(x => x).Wait(ready, s => CorrelationId.Create($"job-{s.Value}")).Then<BarrierStep>().End(s => s.Value).Build();
        var options = DurableTestHosts.CreateOptions();
        Assert.Equal(2, options.StructuredExecution.MaxConcurrentExecutionPathsPerInstance);
        builder.Services.AddOrcaCoreDurableEngine(options).AddWorkflow(flow);
        using var host = builder.Build();
        var handle = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(flow.Reference);
        // Queue nine resumptions before startup so the ninth must wait for a free worker.
        var callback = new ServiceCollection();
        callback.AddSingleton(host.Services.GetRequiredService<IDurableProviderRole>());
        callback.AddSingleton(host.Services.GetRequiredService<IWorkflowEventStore>());
        callback.AddSingleton(host.Services.GetRequiredService<IWorkflowProjectionStore>());
        callback.AddSingleton(host.Services.GetRequiredService<IWorkflowInboxStore>());
        callback.AddOrcaCoreEventReader(ready);
        callback.AddOrcaCoreDurableEventIngress();
        using var ingress = callback.BuildServiceProvider();
        var events = ingress.GetRequiredService<IWorkflowEventIngress>();
        var outputs = new List<Task<int>>();
        for (var n = 0; n < 9; n++)
        {
            var instance = (await handle.StartOrGetAsync(n, StartIdempotencyKey.Create($"job-{n}"), ct)).GetHandleOrThrow();
            var message = WorkflowInboundEvent<int>.Create(ready, EventId.Create($"resume-{n}"),
                CorrelationId.Create($"job-{n}"), null, TimeProvider.System.GetUtcNow(), new WorkflowEventRoute.Direct(instance.InstanceId), n);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(await events.AcceptAsync(message, ct));
            outputs.Add(instance.WaitForOutputAsync(ct).AsTask());
        }
        await host.StartAsync(ct);
        try
        {
            await barrier.EightEntered.Task.WaitAsync(ct);
            // Keep all eight bodies occupied through the five-second recovery
            // scan. A separate recovery budget would admit the ninth early.
            var scanTimeProvider = host.Services.GetRequiredService<TimeProvider>();
            await Task.WhenAny(barrier.Overflow.Task, Task.Delay(TimeSpan.FromSeconds(6), scanTimeProvider, ct));
            barrier.Resume.TrySetResult();
            Assert.Equal(Enumerable.Range(0, 9), await Task.WhenAll(outputs).WaitAsync(ct));
            Assert.Equal(8, barrier.Peak);
        }
        finally
        {
            barrier.Resume.TrySetResult();
            await host.StopAsync(ct);
        }
    }

    private sealed class BarrierStep : IStep<int>
    {
        private int active;
        public int Peak { get; private set; }
        public TaskCompletionSource Overflow { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource EightEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            lock (EightEntered)
            {
                Peak = Math.Max(Peak, ++active);
                if (active == 8) EightEntered.TrySetResult();
                if (active > 8) Overflow.TrySetResult();
            }
            try { await Resume.Task.WaitAsync(token); }
            finally { lock (EightEntered) active--; }
            return new StepResult.Completed();
        }
    }

    // Observe the provider requests from actual workers without reaching into internal options.
    internal static void Observe<T>(IServiceCollection services, Action<object?[]> observe) where T : class
    {
        var factory = services.Single(d => d.ServiceType == typeof(T)).ImplementationFactory!;
        services.AddSingleton<T>(provider =>
        {
            var target = factory(provider);
            // Preserve the provider's fenced scheduler capability without granting
            // this public-surface test assembly a friend reference.
            var port = typeof(T) == typeof(ITimerScheduler)
                ? target.GetType().GetInterfaces().Single(type => type.GetInterfaces().Contains(typeof(T)))
                : typeof(T);
            var instance = DispatchProxy.Create(port, typeof(RequestObserver));
            var proxy = (RequestObserver)instance;
            proxy.Target = target;
            proxy.Observe = observe;
            return (T)instance;
        });
    }

    public class RequestObserver : DispatchProxy
    {
        internal object Target { get; set; } = null!;
        internal Action<object?[]> Observe { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (args is { Length: > 0 }) Observe(args);
            return method!.Invoke(Target, args);
        }
    }
}
