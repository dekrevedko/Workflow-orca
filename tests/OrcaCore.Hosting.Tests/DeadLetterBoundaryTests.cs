using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed class DeadLetterBoundaryTests
{
    private sealed class ScopedAccess : IDeadLetterAuthorization
    {
        internal bool Allowed { get; set; }
        public ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission,
            Guid? episodeId, CancellationToken token) => ValueTask.FromResult<DeadLetterAccess?>(
                new(store, Allowed ? "auditor" : "guest", Allowed ? DeadLetterPermission.Metadata : DeadLetterPermission.None));
    }

    [Fact]
    [Trait("AC", "AC-669")]
    public async Task OnlyAnAuthorizedFirstPagePublishesBoundedBacklogSeries()
    {
        var ct = TestContext.Current.CancellationToken;
        var actor = new ScopedAccess();
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton<IDeadLetterAuthorization>(actor).BuildServiceProvider();
        var store = root.GetRequiredService<IWorkflowDeadLetterStore>();
        var enabled = new AsyncLocal<bool>();
        var samples = new List<(string Instrument, double Value, string Keys, string Values)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, target) =>
        {
            if (instrument.Meter.Name == "OrcaCore.Provider.Abstractions" &&
                instrument.Name is "orca.deadletter.count" or "orca.deadletter.oldest_age")
                target.EnableMeasurementEvents(instrument);
        };
        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            if (!enabled.Value) return;
            var labels = tags.ToArray();
            samples.Add((instrument.Name, value, string.Join("/", labels.Select(x => x.Key)),
                string.Join("/", labels.Select(x => x.Value))));
        }
        listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Record(i, value, tags));
        listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Record(i, value, tags));
        listener.Start();
        enabled.Value = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.QueryAsync(new(), ct));
        actor.Allowed = true;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.QueryAsync(new(Cursor: "invalid"), ct));
        Assert.Empty(samples);
        Assert.Empty((await store.QueryAsync(new(EventId: "private-invoice"), ct)).Items);
        enabled.Value = false;
        Assert.Equal(48, samples.Count);
        Assert.All(samples, sample =>
        {
            Assert.Equal(0, sample.Value);
            Assert.Equal("direction/status/reason", sample.Keys);
            Assert.DoesNotContain("private", sample.Values);
        });
        foreach (var metric in new[] { "orca.deadletter.count", "orca.deadletter.oldest_age" })
            Assert.Equal(24, samples.Where(s => s.Instrument == metric).Select(s => s.Values).Distinct().Count());
    }

    [Fact]
    [Trait("AC", "AC-669")]
    public async Task HostScopesNeverShareAnOperator()
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        services.AddScoped<IDeadLetterAuthorization, ScopedAccess>();
        await using var root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var first = root.CreateAsyncScope();
        await using var next = root.CreateAsyncScope();
        var actor = (ScopedAccess)first.ServiceProvider.GetRequiredService<IDeadLetterAuthorization>();
        actor.Allowed = true;
        var query = first.ServiceProvider.GetRequiredService<IWorkflowDeadLetterStore>();
        Assert.Empty((await query.QueryAsync(new(), ct)).Items);
        var other = next.ServiceProvider.GetRequiredService<IWorkflowDeadLetterStore>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => other.QueryAsync(new(), ct));
        actor.Allowed = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => query.QueryAsync(new(), ct));
    }

    [Fact]
    [Trait("AC", "AC-665")]
    [Trait("AC", "AC-669")]
    public async Task OperatorActionsRequireADurableProviderAndIndependentAuthorization()
    {
        var token = TestContext.Current.CancellationToken;
        var local = new ServiceCollection();
        local.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 2, StepThrottles = [] },
            TransientPools = []
        });
        await using var ephemeral = local.BuildServiceProvider();
        Assert.Null(ephemeral.GetService<IWorkflowDeadLetterStore>());
        Assert.Null(ephemeral.GetService<IWorkflowInboxStore>());
        foreach (var type in new[] { typeof(WorkflowInstanceHandle), typeof(WorkflowInstanceHandle<int>),
                     typeof(DagRunHandle), typeof(IWorkflowEventIngress), typeof(IWorkflowOutboxStore) })
        {
            Assert.False(typeof(IWorkflowDeadLetterStore).IsAssignableFrom(type));
            Assert.DoesNotContain(type.GetMethods(), m => m.Name is "RedriveAsync" or "ResolveAsync" ||
                m.ReturnType == typeof(IWorkflowDeadLetterStore));
        }

        await using var durable = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var recovery = durable.GetRequiredService<IWorkflowDeadLetterStore>();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovery.QueryAsync(new(), token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => recovery.GetAsync(Guid.NewGuid(), true, token));
        var operation = new DeadLetterCommand(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "i/1", 0, 1, "inspect");
        Assert.Equal(DeadLetterOutcome.Denied, (await recovery.RedriveAsync(operation, token)).Outcome);
        Assert.Equal(DeadLetterOutcome.Denied, (await recovery.ResolveAsync(operation, token)).Outcome);
    }
}
