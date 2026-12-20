using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

// Ephemeral work under contention: shared printers, timed-out jobs, cancelled queues and partial failure.
public sealed class InProcessExamples
{
    private static readonly TransientPoolName Printer = TransientPoolName.Create("printer");
    private static readonly WorkflowEventContract CourierCalled =
        WorkflowEventContract.Create(EventName.Create("courier-called"), EventContractVersion.Initial);

    public sealed record Label(string Id, int Copies = 0);

    public sealed class Draft
    {
        public string Id { get; set; } = "";
        public List<string> Lines { get; set; } = [];
    }

    public sealed class Shop
    {
        private int busy;
        private int peak;

        // Decides how one attempt behaves: how long the printer runs, whether it can be stopped and whether it jams.
        public Func<Label, int, (int Milliseconds, bool Stoppable, bool Jams)> Behaviour { get; init; } = (_, _) => (50, true, false);
        public ConcurrentQueue<(string Label, int Attempt, DateTimeOffset At)> Entered { get; } = new();
        public int Peak => Volatile.Read(ref peak);

        public async Task PrintAsync(Label label, int attempt, CancellationToken token)
        {
            var (milliseconds, stoppable, jams) = Behaviour(label, attempt);
            Entered.Enqueue((label.Id, attempt, DateTimeOffset.UtcNow));
            var now = Interlocked.Increment(ref busy);
            lock (Entered) peak = Math.Max(peak, now);
            try
            {
                await Scenario.Takes(milliseconds, stoppable ? token : CancellationToken.None);
                if (jams) throw new IOException("Printer jam.");
            }
            finally { Interlocked.Decrement(ref busy); }
        }
    }

    public sealed class Print(Shop shop) : IStep<Label>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<Label> context, CancellationToken token)
        {
            await shop.PrintAsync(context.State, context.Execution.AttemptNumber, token);
            context.ReplaceState(context.State with { Copies = context.State.Copies + 1 });
            return new StepResult.Completed();
        }
    }

    public sealed class AddLines : IStep<Draft>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Draft> context, CancellationToken token)
        {
            context.State.Lines.Add($"from attempt {context.Execution.AttemptNumber}");
            if (context.Execution.AttemptNumber < 3) throw new IOException("Import interrupted.");
            return new(new StepResult.Completed());
        }
    }

    [Fact]
    public async Task JammedPrinterJobGivesUpItsSlotWhileItWaitsToRetry()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        var shop = new Shop { Behaviour = (label, attempt) => (50, true, label.Id == "jammed" && attempt == 1) };
        using var host = Open(shop);
        await host.StartAsync(ct);
        var print = host.Registry().Register(Begin().Then<Print>().WithTransientPool(Printer).WithRetry(2, TimeSpan.FromSeconds(3))
            .End(s => s.Value.Copies).Build()).GetHandleOrThrow();

        var jammed = await StartAsync(print, "jammed", ct);
        var others = await Task.WhenAll(Enumerable.Range(0, 5).Select(n => StartAsync(print, $"label-{n}", ct)));
        foreach (var label in others) Assert.Equal(1, await label.WaitForOutputAsync(ct));
        Assert.Equal(1, await jammed.WaitForOutputAsync(ct));

        var retried = shop.Entered.Single(entry => entry is { Label: "jammed", Attempt: 2 });
        Assert.All(shop.Entered.Where(entry => entry.Label != "jammed"), entry => Assert.True(entry.At < retried.At));
        Assert.Equal(1, shop.Peak);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task TimedOutPrintKeepsItsSlotUntilThePrinterReallyStops()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        var shop = new Shop { Behaviour = (_, _) => (900, false, false) };
        using var host = Open(shop);
        await host.StartAsync(ct);
        var print = host.Registry().Register(Begin().Then<Print>().WithTransientPool(Printer).WithStepTimeout(TimeSpan.FromMilliseconds(300))
            .End(s => s.Value.Copies).Build()).GetHandleOrThrow();

        var labels = await Task.WhenAll(Enumerable.Range(0, 3).Select(n => StartAsync(print, $"label-{n}", ct)));
        foreach (var label in labels)
        {
            var (_, snapshot) = await label.SettleAsync(ct);
            Assert.Equal(WorkflowInstanceStatus.Failed, snapshot.Status);
            Assert.Equal("WF-STEP-TIMEOUT", snapshot.Failure?.Code);
        }
        Assert.Equal(3, shop.Entered.Count);
        Assert.Equal(1, shop.Peak);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CancellingTheQueueLetsTheRemainingLabelsPrint()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        var shop = new Shop { Behaviour = (_, _) => (700, true, false) };
        using var host = Open(shop);
        await host.StartAsync(ct);
        // The short delay gives the caller a handle before the job reaches the printer.
        var print = host.Registry().Register(Begin().Delay(TimeSpan.FromMilliseconds(1)).Then<Print>().WithTransientPool(Printer)
            .End(s => s.Value.Copies).Build()).GetHandleOrThrow();

        var labels = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => StartAsync(print, $"label-{n}", ct)));
        await Scenario.Eventually(() => Task.FromResult(!shop.Entered.IsEmpty), ct);
        foreach (var label in labels.Take(4)) await label.RequestCancellationAsync(ct);

        foreach (var label in labels.Take(4)) Assert.Equal(WorkflowInstanceStatus.Cancelled, (await label.SettleAsync(ct)).Snapshot.Status);
        foreach (var label in labels.Skip(4)) Assert.Equal(1, await label.WaitForOutputAsync(ct));
        Assert.Equal(1, shop.Peak);
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ShippingOptionsSettleTogetherWhenOneCarrierNeverAnswers()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        var shop = new Shop { Behaviour = (label, attempt) => (20, true, label.Id == "road" && attempt < 3) };
        using var host = Open(shop);
        await host.StartAsync(ct);
        var options = host.Registry().Register(Begin().Parallel<int>(carriers => carriers
                .Branch<Label>(AuthoredBranchId.Create("road"), _ => new("road"), road => road.Then<Print>().WithRetry(3, TimeSpan.FromMilliseconds(50)).Return(s => s.Value.Copies))
                .Branch<Label>(AuthoredBranchId.Create("air"), _ => new("air"), air => air
                    .Wait(CourierCalled, _ => CorrelationId.Create("air"), TimeSpan.FromMilliseconds(400)).Return(_ => 1))
                .Branch<Label>(AuthoredBranchId.Create("sea"), _ => new("sea"), sea => sea.Delay(TimeSpan.FromMilliseconds(200)).Then<Print>().Return(s => s.Value.Copies)))
            .WhenAllOutcomes((s, outcomes) => s.Value with { Id = string.Join(", ", outcomes.Select(Describe)) })
            .End(s => s.Value.Id).Build()).GetHandleOrThrow();

        var order = (await options.StartOrGetAsync("order", StartIdempotencyKey.Create("order"), ct)).GetHandleOrThrow();
        Assert.Equal("road 1, air WF-WAIT-TIMEOUT, sea 1", await order.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);

        static string Describe(BranchOutcome<int> outcome) => outcome switch
        {
            BranchOutcome<int>.Succeeded done => $"{done.BranchId.Value} {done.Result}",
            BranchOutcome<int>.Failed failed => $"{failed.BranchId.Value} {failed.Failure.Code}",
            _ => "unknown"
        };
    }

    [Fact]
    public async Task InterruptedImportDoesNotKeepLinesFromFailedAttempts()
    {
        using var budget = Scenario.Budget(30);
        var ct = budget.Token;
        using var host = Open(new Shop());
        await host.StartAsync(ct);
        var import = host.Registry().Register(Workflow.Ephemeral<Draft>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(id => new Draft { Id = id }).Then<AddLines>().WithRetry(3)
            .End(s => string.Join(", ", s.Value.Lines)).Build()).GetHandleOrThrow();

        var draft = (await import.StartOrGetAsync("draft", StartIdempotencyKey.Create("draft"), ct)).GetHandleOrThrow();
        Assert.Equal("from attempt 3", await draft.WaitForOutputAsync(ct));
        await host.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task HolidayBacklogKeepsEveryOrderSeparate()
    {
        using var budget = Scenario.Budget(60);
        var ct = budget.Token;
        var shop = new Shop { Behaviour = (label, attempt) => (5, true, attempt == 1 && label.Id.EndsWith('3')) };
        using var host = Open(shop, capacity: 8);
        await host.StartAsync(ct);
        var pack = host.Registry().Register(Begin().ForEach<int, Label, string>(s => Enumerable.Range(0, 5).ToArray(), ForEachOptions.Create(5, 3),
                line => new Label($"line-{line.Item}"), line => line.Then<Print>().WithTransientPool(Printer).WithRetry(2).Return(s => $"{s.Value.Id}:{s.Value.Copies}"))
            .WhenAll((s, lines) => s.Value with { Id = $"{s.Value.Id} {string.Join(' ', lines.Select(line => line.Result))}" })
            .End(s => s.Value.Id).Build()).GetHandleOrThrow();

        var outputs = await Task.WhenAll(Enumerable.Range(0, 100).Select(async n =>
            await (await pack.StartOrGetAsync($"order-{n}", StartIdempotencyKey.Create($"order-{n}"), ct)).GetHandleOrThrow().WaitForOutputAsync(ct)));

        for (var n = 0; n < outputs.Length; n++) Assert.Equal($"order-{n} line-0:1 line-1:1 line-2:1 line-3:1 line-4:1", outputs[n]);
        Assert.Equal(600, shop.Entered.Count);
        Assert.InRange(shop.Peak, 1, 8);
        await host.StopAsync(CancellationToken.None);
    }

    private static EphemeralWorkflowBuilder<string, Label> Begin() =>
        Workflow.Ephemeral<Label>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Label(id));

    private static async Task<WorkflowInstanceHandle<int>> StartAsync(EphemeralDefinitionHandle<string, int> definition, string id, CancellationToken token) =>
        (await definition.StartOrGetAsync(id, StartIdempotencyKey.Create(id), token)).GetHandleOrThrow();

    private static IHost Open(Shop shop, int capacity = 1)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(shop).AddTransient<Print>().AddTransient<AddLines>();
        builder.Services.AddOrcaCoreEphemeralEngine(new EphemeralEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 4, StepThrottles = [] },
            TransientPools = [TransientPoolDefinition.Create(Printer, capacity)]
        });
        return builder.Build();
    }
}
