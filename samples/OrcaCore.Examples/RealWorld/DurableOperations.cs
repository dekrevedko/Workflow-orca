using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Examples;

public static partial class RealWorldExamples
{
    private static readonly ResourcePoolName Cutter = ResourcePoolName.Create("laser-cutter");

    private sealed class CutSheet : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Require(context.ResourceLease is not null, "Machine requires an active lease.");
            context.ReplaceState(context.State / 30);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static Task<string> CuttingStation(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var cut = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(lengthCm => lengthCm)
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Cutter)),
                scope => scope.Then<CutSheet>())
            .End(s => s.Value)
            .Build();
        var first = await Start(services, cut, 125, "sheet-1", ct);
        var second = await Start(services, cut, 95, "sheet-2", ct);
        return $"panels {await first.WaitForOutputAsync(ct)} + {await second.WaitForOutputAsync(ct)}";
    }, token, services => services.AddTransient<CutSheet>());

    private static Task<string> PaymentReminder(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var reminder = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(invoice => invoice)
            .Delay(TimeSpan.FromMilliseconds(200)) // Compressed grace period.
            .End(s => $"remind {s.Value}")
            .Build();
        var pending = await Start(services, reminder, "invoice-37", "grace-37", ct);
        return await pending.WaitForOutputAsync(ct);
    }, token);

    private sealed class Bank
    {
        public ConcurrentDictionary<StepOperationId, int> Transfers { get; } = new();
    }

    private sealed class SendPayout(Bank bank) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var amount = bank.Transfers.GetOrAdd(context.Execution.OperationId, context.State);
            if (context.Execution.AttemptNumber == 1)
                throw new IOException("Bank posted transfer but lost the acknowledgement.");
            context.ReplaceState(amount);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static Task<string> Payout(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var payout = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cents => cents)
            .Then<SendPayout>().WithRetry(2, TimeSpan.FromMilliseconds(50))
            .End(s => s.Value)
            .Build();
        var instance = await Start(services, payout, 17500, "payout-33", ct);
        var cents = await instance.WaitForOutputAsync(ct);
        var ledger = services.GetRequiredService<Bank>().Transfers;
        Require(ledger.Values.Single() == cents, "Ledger does not match payout.");
        return $"{ledger.Count} transfer of {cents} cents";
    }, token, services => services.AddSingleton<Bank>().AddTransient<SendPayout>());

    private sealed record Timesheet(string Id, int Hours, int HourlyCents);
    private sealed record PayRun(Timesheet[] Sheets, string[] Payslips);

    private static Task<string> Payroll(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var payroll = Workflow.Durable<PayRun>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Timesheet[]>(sheets => new PayRun(sheets, []))
            .ForEach<Timesheet, Timesheet, string>(s => s.Value.Sheets, ForEachOptions.Create(50, 2),
                item => item.Item, body => body.Return(s => $"{s.Value.Id}={s.Value.Hours * s.Value.HourlyCents}"))
            .WhenAll((run, slips) => run.Value with { Payslips = slips.Select(s => s.Result).ToArray() })
            .End(s => string.Join(",", s.Value.Payslips))
            .Build();
        Timesheet[] sheets = [new("B", 12, 2000), new("A", 40, 2500), new("C", 8, 1800)];
        var run = await Start(services, payroll, sheets, "week-12", ct);
        return await run.WaitForOutputAsync(ct);
    }, token);

    private sealed record Till(int[] Sales, int[] Refunds, int Deposit, int Variance = 0);

    private static Task<string> Reconciliation(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var close = Workflow.Durable<Till>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Till>(till => till)
            .Parallel<int>(totals => totals
                .Branch<int[]>(AuthoredBranchId.Create("sales"), s => s.Value.Sales, b => b.Return(s => s.Value.Sum()))
                .Branch<int[]>(AuthoredBranchId.Create("refunds"), s => s.Value.Refunds, b => b.Return(s => -s.Value.Sum())))
            .WhenAll((s, totals) => s.Value with { Variance = totals.Sum(t => t.Result) - s.Value.Deposit })
            .End(s => $"short by {s.Value.Variance} cents")
            .Build();
        var run = await Start(services, close, new Till([1200, 800], [150, 50], 1750), "register-1", ct);
        return await run.WaitForOutputAsync(ct);
    }, token);

    private sealed record Meter(string Serial, int Period);

    private sealed class ClosePeriod : IStep<Meter>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Meter> context, CancellationToken token)
        {
            Require(context.ResumedEvent is not null, "Period close requires a billing signal.");
            context.ReplaceState(context.State with { Period = context.State.Period + 1 });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static readonly WorkflowEventContract PeriodClosed = Signal("period-closed");

    private static Task<string> MeterRollover(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var billing = Workflow.Durable<Meter>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(serial => new Meter(serial, 1))
            .Wait(PeriodClosed, s => CorrelationId.Create($"{s.Value.Serial}-{s.Value.Period}"))
            .Then<ClosePeriod>()
            .ContinueAsNew(s => s.Value)
            .Build();
        var workflow = Registry(services).Register(billing).GetHandleOrThrow();
        var instance = (await workflow.StartOrGetAsync("meter-9", StartIdempotencyKey.Create("meter-9"), ct)).GetHandleOrThrow();
        var message = WorkflowInboundEvent.Create(PeriodClosed, EventId.Create("close-1"), CorrelationId.Create("meter-9-1"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(instance.InstanceId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Require(await ingress.AcceptAsync(message, ct) is WorkflowEventAcceptanceResult.Accepted, "Period close rejected.");
        while (true)
        {
            var snapshot = await instance.GetSnapshotAsync(ct);
            if (snapshot.ActiveWaits.Any(w => w.CorrelationId?.Value == "meter-9-2")) break;
            Require(snapshot.CompletedAt is null, $"Unexpected meter status {snapshot.Status}. {snapshot.Failure?.Code} {snapshot.Failure?.Message}");
            await Task.Delay(25, ct);
        }
        var next = await instance.GetStateAsync<Meter>(ct);
        await instance.RequestCancellationAsync(ct);
        return $"{next.Serial} waiting for period {next.Period}";
    }, token, services => services.AddOrcaCoreEventReader(PeriodClosed).AddTransient<ClosePeriod>());
}
