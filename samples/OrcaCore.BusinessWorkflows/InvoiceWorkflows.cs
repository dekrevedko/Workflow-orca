using OrcaCore;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

// Plain application data. No test runner or transport dependency.
internal sealed record InvoiceLine(int Number, int Price, int OrderPrice, int Units, int Received,
    bool PriceVerified = false, bool QuantityVerified = false, int Extended = 0, string Trace = "");
internal sealed record Invoice(int Id, InvoiceLine[] Lines, int[] Attachments, bool ScreeningAvailable, int Terms);
internal sealed record Match(Invoice Invoice, int Attempt = 0, int Cycles = 0, int Total = 0, int Checked = 0,
    int Entries = 0, int Debits = 0, int Credits = 0,
    int Variances = 0, int Missing = 0, bool Reviewed = false, bool Protected = false, string Route = "pending")
{
    public string Outcome => Missing > 0 ? "hold" : Variances > 0 ? "dispute" : "matched";

    public Match MergeLines(IReadOnlyList<ForEachItemResult<InvoiceLine>> rows)
    {
        if (rows.Count != Invoice.Lines.Length || rows.Where((v, i) => v.Index != i || v.Result.Number != i + 1 ||
            v.Result.Trace != "price/quantity/extend").Any())
            throw new InvalidOperationException("Missing, reordered or repeated invoice lines.");
        return this with
        {
            Checked = rows.Count,
            Total = rows.Sum(v => v.Result.Extended),
            Variances = rows.Count(v => !v.Result.PriceVerified || !v.Result.QuantityVerified)
        };
    }

    public Match MergeReferences(IReadOnlyList<BranchResult<int>> results)
    {
        if (results.Count != 2 || results[0].Result != Invoice.Lines.Sum(x => x.OrderPrice * x.Units) ||
            results[1].Result != Invoice.Lines.Sum(x => x.Received))
            throw new InvalidOperationException("Join lost a source document.");
        return this;
    }
}

internal static class InvoiceWorkflows
{
    public static readonly TransientPoolName Readers = TransientPoolName.Create("invoice-readers");
    public static readonly ResourcePoolName Ledger = ResourcePoolName.Create("invoice-ledger");
    public static readonly WorkflowEventContract Posted =
        WorkflowEventContract.Create(EventName.Create("invoice.reviewed"), EventContractVersion.Initial);
    public static readonly WorkflowEventContract Approval =
        WorkflowEventContract.Create(EventName.Create("invoice.approval"), EventContractVersion.Initial);
    public static readonly WorkflowEventContract<int> Confirmation =
        WorkflowEventContract<int>.Create(EventName.Create("invoice.confirmation"), EventContractVersion.Initial);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(3);

    // Unroll the twelve journal pairs at authoring time. Each posting is a separate
    // instruction in the plan, with state passed to the next step across the full chain.
    internal const int LinesPerInvoice = 12;

    public static EphemeralWorkflowDefinition<Invoice, Match> Preview()
    {
        var chain = Workflow.Ephemeral<Match>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Invoice>(invoice => new Match(invoice))
            .CompleteWithin(Deadline)
            .Then<LoadOrder>().WithRetry(2, Pause).WithStepTimeout(TimeSpan.FromSeconds(5)).WithTransientPool(Readers)
            .Parallel<int>(branches => branches
                .Branch<Invoice>(AuthoredBranchId.Create("order"), s => s.Value.Invoice,
                    b => b.Delay(Pause).Return(s => s.Value.Lines.Sum(x => x.OrderPrice * x.Units)))
                .Branch<Invoice>(AuthoredBranchId.Create("goods"), s => s.Value.Invoice,
                    b => b.Return(s => s.Value.Lines.Sum(x => x.Received))))
            .WhenAll((s, r) => s.Value.MergeReferences(r))
            .ForEach<InvoiceLine, InvoiceLine, InvoiceLine>(s => s.Value.Invoice.Lines, ForEachOptions.Create(64, 4),
                item => item.Item, b => b.Then<CheckPrice>().Then<CheckQuantity>().Then<Extend>().Return(s => s.Value))
            .WhenAll((s, r) => s.Value.MergeLines(r));
        for (var i = 0; i < LinesPerInvoice; i++)
            chain = chain.Then<DraftDebit>().Then<DraftCredit>();
        return chain
            .If(s => s.Value.Variances > 0, b => b.Then<OpenDispute>(), b => b.Then<AcceptMatch>())
            .While(s => s.Value.Cycles < s.Value.Invoice.Terms, b => b.Then<CheckTerm>())
            .Delay(Pause)
            .ForEach<int, int, int>(s => s.Value.Invoice.Attachments, ForEachOptions.Create(8, 2),
                i => i.Item, b => b.Then<CheckEvidence>().Return(s => s.Value))
            .WhenAllOutcomes((s, r) => MergeEvidence(s.Value, r))
            .Parallel<bool>(branches => branches
                .Branch<bool>(AuthoredBranchId.Create("screening"), s => s.Value.Invoice.ScreeningAvailable,
                    b => b.Then<Screen>().Return(s => s.Value))
                .Branch<bool>(AuthoredBranchId.Create("tax"), s => s.Value.Total > 0, b => b.Return(s => s.Value)))
            .WhenAllOutcomes((s, r) => MergeScreening(s.Value, r))
            .Then(c => { c.ReplaceState(c.State with { Reviewed = true }); return ValueTask.CompletedTask; })
            .End(s => s.Value, WorkflowOutcomeName.Create("previewed")).Build();
    }

    public static DurableWorkflowDefinition<Invoice, Match> Reconcile()
    {
        var chain = Workflow.Durable<Match>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<Invoice>(invoice => new Match(invoice))
            .CompleteWithin(Deadline)
            .Then<LoadOrder>().WithRetry(2, Pause).WithStepTimeout(TimeSpan.FromSeconds(5))
            .Parallel<int>(branches => branches
                .Branch<Invoice>(AuthoredBranchId.Create("order"), s => s.Value.Invoice,
                    b => b.Delay(Pause).Return(s => s.Value.Lines.Sum(x => x.OrderPrice * x.Units)))
                .Branch<Invoice>(AuthoredBranchId.Create("goods"), s => s.Value.Invoice,
                    b => b.Return(s => s.Value.Lines.Sum(x => x.Received))))
            .WhenAll((s, r) => s.Value.MergeReferences(r))
            .ForEach<InvoiceLine, InvoiceLine, InvoiceLine>(s => s.Value.Invoice.Lines, ForEachOptions.Create(64, 4),
                item => item.Item, b => b.Then<CheckPrice>().Then<CheckQuantity>().Then<Extend>().Return(s => s.Value))
            .WhenAll((s, r) => s.Value.MergeLines(r));
        for (var i = 0; i < LinesPerInvoice; i++)
            chain = chain.Then<DraftDebit>().Then<DraftCredit>();
        return chain
            .If(s => s.Value.Variances > 0, b => b.Then<OpenDispute>(), b => b.Then<AcceptMatch>())
            .While(s => s.Value.Cycles < s.Value.Invoice.Terms, b => b.Then<CheckTerm>())
            .Delay(Pause)
            .ForEach<int, int, int>(s => s.Value.Invoice.Attachments, ForEachOptions.Create(8, 2),
                i => i.Item, b => b.Then<CheckEvidence>().Return(s => s.Value))
            .WhenAllOutcomes((s, r) => MergeEvidence(s.Value, r))
            .Parallel<bool>(branches => branches
                .Branch<bool>(AuthoredBranchId.Create("screening"), s => s.Value.Invoice.ScreeningAvailable,
                    b => b.Then<Screen>().Return(s => s.Value))
                .Branch<bool>(AuthoredBranchId.Create("tax"), s => s.Value.Total > 0, b => b.Return(s => s.Value)))
            .WhenAllOutcomes((s, r) => MergeScreening(s.Value, r))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Ledger)),
                lease => lease.Then<RegisterMatch>())
            .Publish(Posted, s => CorrelationId.Create($"invoice-{s.Value.Invoice.Id}"))
            .End(s => s.Value, WorkflowOutcomeName.Create("reviewed")).Build();
    }

    private static Match MergeEvidence(Match state, IReadOnlyList<ForEachItemOutcome<int>> outcomes)
    {
        if (outcomes.Count != state.Invoice.Attachments.Length ||
            outcomes.Where((item, i) => item.Index != i || (state.Invoice.Attachments[i] == 0
                ? item is not ForEachItemOutcome<int>.Failed { Failure.Code: "EVIDENCE_MISSING" }
                : item is not ForEachItemOutcome<int>.Succeeded ok || ok.Result != state.Invoice.Attachments[i])).Any())
            throw new InvalidOperationException("Incomplete evidence.");
        return state with { Missing = outcomes.Count(x => x is ForEachItemOutcome<int>.Failed) };
    }

    private static Match MergeScreening(Match state, IReadOnlyList<BranchOutcome<bool>> outcomes)
    {
        if (outcomes.Count != 2 ||
            !outcomes[0].BranchId.Equals(AuthoredBranchId.Create("screening")) ||
            !outcomes[1].BranchId.Equals(AuthoredBranchId.Create("tax")) ||
            outcomes[1] is not BranchOutcome<bool>.Succeeded { Result: true } ||
            (state.Invoice.ScreeningAvailable
                ? outcomes[0] is not BranchOutcome<bool>.Succeeded { Result: true }
                : outcomes[0] is not BranchOutcome<bool>.Failed { Failure.Code: "EVIDENCE_MISSING" }))
            throw new InvalidOperationException("Incomplete screening.");
        return state with { Missing = state.Missing + outcomes.Count(x => x is not BranchOutcome<bool>.Succeeded { Result: true }) };
    }
}
