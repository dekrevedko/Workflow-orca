using OrcaCore;
using OrcaCore.Abstractions.Providers;

internal sealed record Document(int Id, int Amount, bool Restricted, bool Signed);
internal sealed record Job(Document Document, string Role)
{
    public string Key => $"document-{Document.Id}-{Role}";
    public int DelayMs => Role switch
    {
        "manager" => 240,
        "compliance" => 120,
        "signature" => 40,
        _ => throw new ArgumentOutOfRangeException(nameof(Role))
    };
    public Verdict Check() => new(this, Role switch
    {
        "manager" => Document.Amount <= 5000,
        "compliance" => !Document.Restricted,
        "signature" => Document.Signed,
        _ => throw new ArgumentOutOfRangeException(nameof(Role))
    });
}
internal sealed record Verdict(Job Job, bool Passed);
internal sealed record Decision(int Id, string Outcome)
{
    public static Decision Join(Document doc, Verdict manager, Verdict compliance, Verdict signature)
    {
        if (manager.Job != new Job(doc, "manager") || compliance.Job != new Job(doc, "compliance") ||
            signature.Job != new Job(doc, "signature"))
            throw new InvalidOperationException("Cross-document or cross-role result.");
        return new(doc.Id, !compliance.Passed ? "blocked" : !manager.Passed ? "declined" :
            !signature.Passed ? "needs-signature" : "approved");
    }
}
internal sealed record Subscription(int Batch, string Subscriber, string? Summary = null);

internal static class Events
{
    public static readonly WorkflowEventContract<Job> Requested = Contract<Job>("review.requested");
    public static readonly WorkflowEventContract<Verdict> Completed = Contract<Verdict>("review.completed");
    public static readonly WorkflowEventContract<Decision> Decided = Contract<Decision>("document.decided");
    public static readonly WorkflowEventContract Activate =
        WorkflowEventContract.Create(EventName.Create("subscription.activate"), EventContractVersion.Initial);
    public static CorrelationId Subscriber(Subscription item) => CorrelationId.Create($"{item.Subscriber}-{item.Batch}");
    public static readonly WorkflowEventContract<string> Summary = Contract<string>("batch.closed");
    public static CorrelationId Batch(int batch) => CorrelationId.Create($"batch-{batch}");
    private static WorkflowEventContract<T> Contract<T>(string name) =>
        WorkflowEventContract<T>.Create(EventName.Create(name), EventContractVersion.Initial);
}

internal sealed class ReadReview : IStep<Verdict>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<Verdict> context, CancellationToken token)
    {
        var answer = context.ResumedEvent?.GetPayload(Events.Completed);
        if (answer is null || answer.Job != context.State.Job)
            throw new InvalidOperationException("Incorrect reviewer or document.");
        context.ReplaceState(answer);
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class ReadSummary : IStep<Subscription>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<Subscription> context, CancellationToken token)
    {
        var summary = context.ResumedEvent?.GetPayload(Events.Summary)
            ?? throw new InvalidOperationException("Missing batch results.");
        context.ReplaceState(context.State with { Summary = summary });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}

internal sealed class Lifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
        Task.FromResult(record.Kind == "workflow-lifecycle-v1" ? DispatchResult.Success : DispatchResult.PermanentFailure);
}
