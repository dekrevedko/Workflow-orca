using OrcaCore;
using OrcaCore.Dag;

// A second, outer fork. Reconciliation has its own item and branch scopes.
internal static class InvoiceBoundaries
{
    public static DurableWorkflowDefinition<Invoice, bool> CreditCheck() =>
        Workflow.Durable<Invoice>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Invoice>(i => i).Delay(TimeSpan.FromMilliseconds(75))
            .End(s => s.Value.Lines.Sum(l => l.Price * l.Units) <= 5000).Build();

    public static DurableWorkflowDefinition<Match, Match> File() =>
        Workflow.Durable<Match>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Match>(m => m).End(s => s.Value).Build();

    public static DagDefinitionHandle<Invoice> Register(IDagDefinitionRegistry registry,
        DurableWorkflowDefinition<Invoice, Match> reconciliation, DurableWorkflowDefinition<Invoice, bool> credit,
        DurableWorkflowDefinition<Match, Match> filing, out DagNodeRef<Match> last)
    {
        var graph = OrcaCore.Dag.Dag.Define<Invoice>(DefinitionId.New(), DefinitionVersion.Initial);
        var match = graph.Node(DagNodeId.Create("match"), reconciliation.Reference).MapInput(c => c.RunInput);
        var limit = graph.Node(DagNodeId.Create("credit"), credit.Reference).MapInput(c => c.RunInput);
        last = graph.Node(DagNodeId.Create("file"), filing.Reference).DependsOn(match, limit)
            .MapInput(c => c.OutputOf(limit) ? c.OutputOf(match) :
                c.OutputOf(match) with { Missing = c.OutputOf(match).Missing + 1 });
        return registry.Register(graph.Build()).GetHandleOrThrow();
    }

    // A long-lived accounting cycle waits before every rollover.
    public static DurableWorkflowDefinition<int> AccountingCycle() =>
        Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n)
            .Wait(InvoiceWorkflows.Approval, s => CycleKey(s.Value), TimeSpan.FromMinutes(5))
            .Then<AwaitConfirmation>().Then<ReadConfirmation>()
            .Parallel<int>(branches => branches
                .Branch<int>(AuthoredBranchId.Create("controller"), s => 2 * s.Value, b => b
                    .Wait(InvoiceWorkflows.Confirmation, s => SignoffKey(s.Value))
                    .Then<ReadConfirmation>().Return(s => s.Value))
                .Branch<int>(AuthoredBranchId.Create("treasury"), s => 2 * s.Value + 1, b => b
                    .Wait(InvoiceWorkflows.Confirmation, s => SignoffKey(s.Value))
                    .Then<ReadConfirmation>().Return(s => s.Value)))
            .WhenAll((s, r) => r.Count == 2 && r[0].Result == 2 * s.Value && r[1].Result == 2 * s.Value + 1
                ? s.Value : throw new InvalidOperationException("Mismatched signoffs."))
            .ContinueAsNew(s => s.Value + 1).Build();

    public static CorrelationId SignoffKey(int n) => CorrelationId.Create($"signoff-{n}");
    public static CorrelationId CycleKey(int n) => CorrelationId.Create($"period-{n}");
    public static CorrelationId ConfirmationKey(int n) => CorrelationId.Create($"confirm-{n}");
}

internal sealed class AwaitConfirmation : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> c, CancellationToken token) =>
        ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent<int>(
            InvoiceWorkflows.Confirmation, InvoiceBoundaries.ConfirmationKey(c.State)));
}

internal sealed class ReadConfirmation : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> c, CancellationToken token)
    {
        if (c.ResumedEvent?.GetPayload(InvoiceWorkflows.Confirmation) != c.State)
            throw new InvalidOperationException("Confirmation for the wrong accounting period.");
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class AwaitApproval : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> c, CancellationToken token) =>
        ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(
            InvoiceWorkflows.Approval, InvoiceBoundaries.CycleKey(c.State)));
}
