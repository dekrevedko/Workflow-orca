using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Integration.Tests.RealWorld;

// Signals combined with loops, rollover, fan-out, timeouts and publication, on three workers.
[Trait("Category", "PostgreSql")]
[Trait("Container", "PostgreSql")]
public sealed class EventConversationExamples(ScenarioDatabase database) : IClassFixture<ScenarioDatabase>
{
    private static readonly WorkflowEventContract<string> Update = Contract("case-updated");
    private static readonly WorkflowEventContract<string> Request = Contract("quote-requested");
    private static readonly WorkflowEventContract<string> Reply = Contract("quote-sent");

    public sealed record Case(string Id, int Count = 0, string Notes = "");

    public sealed class Journal
    {
        public ConcurrentDictionary<string, string> Entries { get; } = new();
    }

    public sealed class Append(Journal journal) : IStep<Case>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Case> context, CancellationToken token)
        {
            var text = context.ResumedEvent?.GetPayload(Update) ?? "missing";
            journal.Entries[$"{context.State.Id}/{context.State.Count}"] = text;
            context.ReplaceState(context.State with { Count = context.State.Count + 1, Notes = $"{context.State.Notes}{text} " });
            return new(new StepResult.Completed());
        }
    }

    public sealed class AskSupplier : IStep<Case>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Case> context, CancellationToken token)
        {
            context.ReplaceState(context.State with { Notes = $"{context.State.Notes}ask " });
            return new(new StepResult.WaitForEvent<string>(Update, CorrelationId.Create(context.State.Id)));
        }
    }

    public sealed class CallCarrier : IStep<Case>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Case> context, CancellationToken token) =>
            throw new IOException("Carrier is unavailable.");
    }

    [Fact]
    public async Task ParcelScansArrivingInOneBurstAreAppliedInOrder()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var tracking = Open().While(s => s.Value.Count < 10, scan => scan
                .Wait(Update, s => CorrelationId.Create(s.Value.Id)).Then<Append>())
            .End(s => s.Value.Notes.Trim()).Build();
        await using var workers = await Workers(ct, tracking);

        var parcels = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => workers[n].StartAsync(tracking, $"parcel-{n}", $"parcel-{n}", ct)));
        await Task.WhenAll(parcels.Select(async (parcel, n) =>
        {
            for (var scan = 0; scan < 10; scan++)
                Accepted(await workers[n + scan].SendAsync(Update, $"scan-{n}-{scan}", $"parcel-{n}",
                    new WorkflowEventRoute.Correlation(tracking.DefinitionId), $"{scan}", ct));
        }));

        foreach (var parcel in parcels) Assert.Equal("0 1 2 3 4 5 6 7 8 9", await parcel.WaitForOutputAsync(ct));
    }

    [Fact]
    public async Task UtilityMeterKeepsEveryReadingAcrossGenerations()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var meter = Workflow.Durable<Case>(DefinitionId.New(), DefinitionVersion.Initial).Init<Case>(previous => previous)
            .Wait(Update, s => CorrelationId.Create(s.Value.Id)).Then<Append>()
            .ContinueAsNew(s => s.Value).Build();
        await using var workers = new WorkerGroup(await database.CreateAsync(ct), engine => engine.AddWorkflow(meter)) { Services = Steps(journal) };
        for (var n = 0; n < 3; n++) await workers.AddAsync(ct);

        var meters = await Task.WhenAll(Enumerable.Range(0, 4).Select(async n => (await workers[n].Registry()
            .GetRequiredHandle(meter.Reference).StartOrGetAsync(new Case($"meter-{n}"), StartIdempotencyKey.Create($"meter-{n}"), ct)).GetHandleOrThrow()));
        for (var reading = 0; reading < 8; reading++)
            for (var n = 0; n < meters.Length; n++)
                Accepted(await workers[reading].SendAsync(Update, $"reading-{n}-{reading}", $"meter-{n}",
                    new WorkflowEventRoute.Direct(meters[n].InstanceId), $"{reading}", ct));

        await Scenario.Eventually(() => Task.FromResult(journal.Entries.Count == 32), ct);
        Assert.All(journal.Entries, entry => Assert.EndsWith($"/{entry.Value}", entry.Key));
        foreach (var running in meters)
        {
            await Scenario.Eventually(async () => (await running.GetSnapshotAsync(ct)).ActiveWaits.Count == 1, ct);
            Assert.Equal(WorkflowTerminationStatus.Terminated, await running.TerminateAsync(ct));
        }
    }

    [Fact]
    public async Task BuyersAndSuppliersNegotiateThroughPublishedEvents()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var supplier = Workflow.Durable<Case>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Case(id))
            .Wait(Request, s => CorrelationId.Create(s.Value.Id))
            .Publish(Reply, s => CorrelationId.Create(s.Value.Id), s => $"quote for {s.Value.Id}")
            .End(s => s.Value.Id).Build();
        var buyer = Workflow.Durable<Case>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Case(id))
            .While(s => s.Value.Count < 3, round => round
                .Publish(Request, s => CorrelationId.Create($"{s.Value.Id}.{s.Value.Count}"), s => "please quote")
                .Wait(Reply, s => CorrelationId.Create($"{s.Value.Id}.{s.Value.Count}"), TimeSpan.FromMinutes(1))
                .Then<ReadQuote>())
            .End(s => s.Value.Notes.Trim()).Build();

        var market = new Market { Supplier = supplier, Buyer = buyer.DefinitionId };
        await using var workers = new WorkerGroup(await database.CreateAsync(ct), engine => engine.AddWorkflow(supplier).AddWorkflow(buyer))
        {
            Services = services => services.AddTransient<ReadQuote>()
                .AddOrcaCoreEventWriter(Request).AddOrcaCoreEventWriter(Reply)
                .AddSingleton<IWorkflowEventDispatcher>(market)
        };
        for (var n = 0; n < 3; n++) market.Receivers.Add(await workers.AddAsync(ct));

        var orders = await Task.WhenAll(Enumerable.Range(0, 12).Select(n => workers[n].StartAsync(buyer, $"order-{n}", $"order-{n}", ct)));
        for (var n = 0; n < orders.Length; n++)
            Assert.Equal($"quote for order-{n}.0 quote for order-{n}.1 quote for order-{n}.2", await orders[n].WaitForOutputAsync(ct));
        Assert.Equal(72, market.Delivered.Count);
    }

    public sealed class ReadQuote : IStep<Case>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Case> context, CancellationToken token)
        {
            context.ReplaceState(context.State with
            {
                Count = context.State.Count + 1,
                Notes = $"{context.State.Notes}{context.ResumedEvent?.GetPayload(Reply) ?? "missing"} "
            });
            return new(new StepResult.Completed());
        }
    }

    // Forwards each published event to another worker's ingress, as a message broker would.
    private sealed class Market : IWorkflowEventDispatcher
    {
        private int turn;
        internal List<IHost> Receivers { get; } = [];
        internal ConcurrentDictionary<string, string> Delivered { get; } = new();
        internal required DurableWorkflowDefinition<string, string> Supplier { get; init; }
        internal required DefinitionId Buyer { get; init; }

        public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            var asking = message.EventContract.EventName.Equals(Request.EventName);
            var contract = asking ? Request : Reply;
            var reference = message.CorrelationId.Value;
            WorkflowEventRoute route = asking
                ? new WorkflowEventRoute.StartOrDeliver<string>(Supplier.DefinitionId, Supplier.DefinitionVersion, StartIdempotencyKey.Create(reference), reference)
                : new WorkflowEventRoute.Correlation(Buyer);
            var receiver = Receivers[Interlocked.Increment(ref turn) % Receivers.Count];
            var result = await receiver.SendAsync(contract, message.EventId.Value, reference, route, message.GetPayload(contract), token);
            if (result is WorkflowEventAcceptanceResult.Rejected rejected)
                return new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("rejected", rejected.Reason.ToString()));
            Delivered[message.EventId.Value] = reference;
            return new WorkflowEventDispatchResult.Succeeded();
        }
    }

    [Fact]
    public async Task AppointmentConfirmationsRacingTheirDeadlineHaveOneWinner()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var journal = new Journal();
        var appointment = Open().Wait(Update, s => CorrelationId.Create(s.Value.Id), TimeSpan.FromSeconds(2))
            .Then<Append>().End(s => s.Value.Notes.Trim()).Build();
        await using var workers = await Workers(ct, appointment, journal);

        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(async n =>
        {
            var visit = await workers[n].StartAsync(appointment, $"visit-{n}", $"visit-{n}", ct);
            // Deliver from 300 ms before to 300 ms after the deadline.
            var deadline = (await visit.GetSnapshotAsync(ct)).ActiveWaits.SingleOrDefault()?.Deadline ?? DateTimeOffset.UtcNow;
            var wait = deadline - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(n * 10 - 300);
            if (wait > TimeSpan.Zero) await Scenario.Takes((int)wait.TotalMilliseconds, ct);
            var reply = await workers[n + 1].SendAsync(Update, $"confirm-{n}", $"visit-{n}", new WorkflowEventRoute.Direct(visit.InstanceId), $"yes-{n}", ct);
            var (output, snapshot) = await visit.SettleAsync(ct);
            return (n, reply, output, snapshot);
        }));

        Assert.Contains(results, result => result.snapshot.Status == WorkflowInstanceStatus.Completed);
        foreach (var (n, reply, output, snapshot) in results)
        {
            if (snapshot.Status == WorkflowInstanceStatus.Completed)
            {
                Accepted(reply);
                Assert.Equal($"yes-{n}", output);
            }
            else
            {
                Assert.Equal("WF-WAIT-TIMEOUT", snapshot.Failure?.Code);
                Assert.DoesNotContain($"visit-{n}/0", journal.Entries.Keys);
            }
        }
    }

    [Fact]
    public async Task RestaurantTicketCollectsEveryDishInMenuOrder()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var ticket = Open().ForEach<int, Case, string>(s => Enumerable.Range(0, 40).ToArray(), ForEachOptions.Create(50, 4),
                dish => new Case($"dish-{dish.Item}"), dish => dish
                    .Wait(Update, s => CorrelationId.Create(s.Value.Id), TimeSpan.FromMinutes(1)).Then<Append>().Return(s => s.Value.Notes.Trim()))
            .WhenAll((s, dishes) => s.Value with { Notes = string.Join(' ', dishes.Select(dish => dish.Result)) })
            .End(s => s.Value.Notes).Build();
        await using var workers = await Workers(ct, ticket);

        // The kitchen finishes the last dish first. Most events arrive long before their item is admitted.
        var order = await workers[0].StartAsync(ticket, "table-4", "table-4", ct);
        await Task.WhenAll(Enumerable.Range(0, 40).Reverse().Select(async dish => Accepted(await workers[dish].SendAsync(
            Update, $"ready-{dish}", $"dish-{dish}", new WorkflowEventRoute.Direct(order.InstanceId), $"{dish}", ct))));

        Assert.Equal(string.Join(' ', Enumerable.Range(0, 40)), await order.WaitForOutputAsync(ct));
    }

    [Fact]
    public async Task ProductRecallReachesEveryJobThatHasNotParkedYet()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var production = Open().Delay(TimeSpan.FromSeconds(3)).Wait(Update, _ => CorrelationId.Create("lot-6"), TimeSpan.FromSeconds(30))
            .Then<Append>().End(s => s.Value.Notes.Trim()).Build();
        await using var workers = await Workers(ct, production);

        var jobs = await Task.WhenAll(Enumerable.Range(0, 6).Select(n => workers[n].StartAsync(production, $"line-{n}", $"line-{n}", ct)));
        Accepted(await workers[0].SendAsync(Update, "recall-6", "lot-6", new WorkflowEventRoute.DefinitionFanout(production.DefinitionId), "quarantine", ct));
        foreach (var job in jobs) Assert.Equal("quarantine", await job.WaitForOutputAsync(ct));

        // A job created after the recall was accepted is not one of its targets.
        var later = await workers[1].StartAsync(production, "line-late", "line-late", ct);
        await Scenario.Eventually(async () => (await later.GetSnapshotAsync(ct)).ActiveWaits.Count == 1, ct);
        await later.TerminateAsync(ct);
    }

    [Fact]
    public async Task SupplierRoundsPairEachDynamicRequestWithItsOwnReply()
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var negotiation = Open().While(s => s.Value.Count < 4, round => round.Then<AskSupplier>().WithRetry(2).Then<Append>())
            .End(s => s.Value.Notes.Trim()).Build();
        await using var workers = await Workers(ct, negotiation);

        var deal = await workers[0].StartAsync(negotiation, "steel", "steel", ct);
        for (var round = 0; round < 4; round++)
            Accepted(await workers[round].SendAsync(Update, $"offer-{round}", "steel", new WorkflowEventRoute.Direct(deal.InstanceId), $"{100 - round}", ct));

        Assert.Equal("ask 100 ask 99 ask 98 ask 97", await deal.WaitForOutputAsync(ct));
    }

    [Theory]
    [InlineData("event")]
    [InlineData("event with a limit")]
    [InlineData("delay")]
    [InlineData("retry delay")]
    [InlineData("parallel waits")]
    [InlineData("one wait per item")]
    [InlineData("wait inside a loop")]
    public async Task CancelledCaseReleasesItsReferenceForAReplacement(string parkedOn)
    {
        using var budget = Scenario.Budget();
        var ct = budget.Token;
        var hour = TimeSpan.FromHours(1);
        var work = parkedOn switch
        {
            "event" => Open().Wait(Update, _ => CorrelationId.Create("ref-1")),
            "event with a limit" => Open().Wait(Update, _ => CorrelationId.Create("ref-1"), hour),
            "delay" => Open().Delay(hour),
            "retry delay" => Open().Then<CallCarrier>().WithRetry(5, hour),
            "parallel waits" => Open().Parallel<int>(both => both
                    .Branch<int>(AuthoredBranchId.Create("paper"), _ => 0, b => b.Wait(Update, _ => CorrelationId.Create("ref-1")).Return(_ => 1))
                    .Branch<int>(AuthoredBranchId.Create("clock"), _ => 0, b => b.Delay(hour).Return(_ => 1)))
                .WhenAllOutcomes((s, _) => s.Value),
            "one wait per item" => Open().ForEach<int, int, int>(_ => Enumerable.Range(1, 20).ToArray(), ForEachOptions.Create(20, 4), i => i.Item,
                    item => item.Wait(Update, s => CorrelationId.Create($"ref-{s.Value}")).Return(_ => 1))
                .WhenAllOutcomes((s, _) => s.Value),
            _ => Open().While(_ => true, loop => loop.Wait(Update, _ => CorrelationId.Create("ref-1")).Then<Append>())
        };
        var definition = work.End(s => s.Value.Id).Build();
        await using var workers = await Workers(ct, definition);

        async Task<WorkflowInstanceSnapshot> WaitUntilParked(WorkflowInstanceHandle instance)
        {
            // Start can return while the execution owner is still advancing the workflow.
            var snapshot = await instance.GetSnapshotAsync(ct);
            while (snapshot.Status != WorkflowInstanceStatus.Waiting && snapshot.CompletedAt is null)
            {
                await Scenario.Takes(50, ct);
                snapshot = await instance.GetSnapshotAsync(ct);
            }
            Assert.Equal(WorkflowInstanceStatus.Waiting, snapshot.Status);
            return snapshot;
        }

        var first = await workers[0].StartAsync(definition, "first", "first", ct);
        var parked = await WaitUntilParked(first);
        var elsewhere = await workers[1].Registry().GetRequiredHandle(definition.Reference).GetInstanceAsync(first.InstanceId, ct);
        Assert.Equal(WorkflowCancellationRequestStatus.Requested, await elsewhere.RequestCancellationAsync(ct));
        var (_, cancelled) = await first.SettleAsync(ct);
        Assert.Equal(WorkflowInstanceStatus.Cancelled, cancelled.Status);
        Assert.Empty(cancelled.ActiveWaits);

        var late = await workers[2].SendAsync(Update, "late", "ref-1", new WorkflowEventRoute.Direct(first.InstanceId), "late", ct);
        Assert.IsType<WorkflowEventAcceptanceRejection.DirectInstanceTerminal>(Assert.IsType<WorkflowEventAcceptanceResult.Rejected>(late).Reason);

        var replacement = await workers[2].StartAsync(definition, "second", "second", ct);
        var reparked = await WaitUntilParked(replacement);
        Assert.Equal(parked.ActiveWaits.Count, reparked.ActiveWaits.Count);
        await replacement.TerminateAsync(ct);
    }

    private static DurableWorkflowBuilder<string, Case> Open() =>
        Workflow.Durable<Case>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(id => new Case(id));

    private static WorkflowEventContract<string> Contract(string name) =>
        WorkflowEventContract<string>.Create(EventName.Create(name), EventContractVersion.Initial);

    private static void Accepted(WorkflowEventAcceptanceResult result) => Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(result);

    private static Action<IServiceCollection> Steps(Journal journal) => services => services.AddSingleton(journal)
        .AddOrcaCoreEventReader(Update).AddTransient<Append>().AddTransient<AskSupplier>().AddTransient<CallCarrier>();

    private async Task<WorkerGroup> Workers<TOutput>(CancellationToken token, DurableWorkflowDefinition<string, TOutput> definition, Journal? journal = null)
    {
        var workers = new WorkerGroup(await database.CreateAsync(token), engine => engine.AddWorkflow(definition)) { Services = Steps(journal ?? new()) };
        for (var n = 0; n < 3; n++) await workers.AddAsync(token);
        return workers;
    }
}
