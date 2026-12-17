using OrcaCore;

internal interface IOrderLookup
{
    ValueTask LoadAsync(int invoiceId, int attempt, CancellationToken token);
}

internal sealed class LoadOrder(IOrderLookup source) : IStep<Match>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<Match> context, CancellationToken token)
    {
        var attempt = context.Execution.AttemptNumber;
        await source.LoadAsync(context.State.Invoice.Id, attempt, token);
        context.ReplaceState(context.State with { Attempt = attempt });
        return new StepResult.Completed();
    }
}

internal abstract class Update<T> : IStep<T>
{
    protected abstract T Apply(T state);
    public ValueTask<StepResult> ExecuteAsync(StepContext<T> context, CancellationToken token)
    {
        context.ReplaceState(Apply(context.State));
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class CheckPrice : Update<InvoiceLine>
{
    protected override InvoiceLine Apply(InvoiceLine row) => row with { PriceVerified = row.Price == row.OrderPrice, Trace = row.Trace + "price" };
}

internal sealed class CheckQuantity : Update<InvoiceLine>
{
    protected override InvoiceLine Apply(InvoiceLine row) => row with { QuantityVerified = row.Units == row.Received, Trace = row.Trace + "/quantity" };
}

internal sealed class Extend : Update<InvoiceLine>
{
    protected override InvoiceLine Apply(InvoiceLine row) => row with { Extended = checked(row.Price * row.Units), Trace = row.Trace + "/extend" };
}

// Draft journal entries are state only. A dispute or hold must never post a payment.
internal sealed class DraftDebit : Update<Match>
{
    protected override Match Apply(Match state)
    {
        if (state.Entries % 2 != 0 || state.Debits != state.Credits)
            throw new InvalidOperationException("Previous journal pair is incomplete.");
        var line = state.Invoice.Lines[state.Entries / 2];
        return state with { Entries = state.Entries + 1, Debits = checked(state.Debits + line.Price * line.Units) };
    }
}

internal sealed class DraftCredit : Update<Match>
{
    protected override Match Apply(Match state)
    {
        if (state.Entries % 2 != 1 || state.Credits >= state.Debits)
            throw new InvalidOperationException("Missing journal debit.");
        return state with { Entries = state.Entries + 1, Credits = state.Debits };
    }
}

internal sealed class CheckTerm : Update<Match>
{
    protected override Match Apply(Match state) => state with { Cycles = state.Cycles + 1 };
}

internal sealed class OpenDispute : Update<Match>
{
    protected override Match Apply(Match state) => state.Variances > 0 ? state with { Route = "dispute" } :
        throw new InvalidOperationException("Matched invoice entered dispute.");
}

internal sealed class AcceptMatch : Update<Match>
{
    protected override Match Apply(Match state) => state.Variances == 0 ? state with { Route = "reconcile" } :
        throw new InvalidOperationException("Discrepancy skipped dispute.");
}

internal sealed class MissingEvidence(string message) : OrcaCoreException("EVIDENCE_MISSING", message);

internal sealed class CheckEvidence : IStep<int>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token) =>
        ValueTask.FromResult<StepResult>(context.State > 0 ? new StepResult.Completed() :
            new StepResult.Failed(new MissingEvidence("No receipt.")));
}

internal sealed class Screen : IStep<bool>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<bool> context, CancellationToken token) =>
        ValueTask.FromResult<StepResult>(context.State ? new StepResult.Completed() :
            new StepResult.Failed(new MissingEvidence("Screening unavailable.")));
}

internal sealed class RegisterMatch : IStep<Match>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<Match> context, CancellationToken token)
    {
        if (context.ResourceLease is null) throw new InvalidOperationException("Missing ledger lease.");
        context.ReplaceState(context.State with { Reviewed = true, Protected = true });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
