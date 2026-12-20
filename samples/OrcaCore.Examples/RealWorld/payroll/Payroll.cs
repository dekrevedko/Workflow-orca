using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Payroll
{
    private sealed record Timesheet(string Id, int Hours, int HourlyCents);
    private sealed record PayRun(Timesheet[] Sheets, string[] Payslips);

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var payroll = Workflow.Durable<PayRun>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Timesheet[]>(sheets => new PayRun(sheets, []))
            .ForEach<Timesheet, Timesheet, string>(s => s.Value.Sheets, ForEachOptions.Create(50, 2),
                item => item.Item, body => body.Return(s => $"{s.Value.Id}={s.Value.Hours * s.Value.HourlyCents}"))
            // The join returns payslips in timesheet order.
            .WhenAll((run, slips) => run.Value with { Payslips = slips.Select(s => s.Result).ToArray() })
            .End(s => string.Join(",", s.Value.Payslips))
            .Build();
        Timesheet[] sheets = [new("B", 12, 2000), new("A", 40, 2500), new("C", 8, 1800)];
        var run = await Start(services, payroll, sheets, "week-12", ct);
        return await run.WaitForOutputAsync(ct);
    }, token);
}
