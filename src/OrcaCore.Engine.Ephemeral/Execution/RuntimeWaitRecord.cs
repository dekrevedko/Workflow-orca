using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal sealed class RuntimeWaitRecord
{
    internal RuntimeWaitRecord(
        WorkflowEventContract eventContract,
        CorrelationId? correlationId,
        BranchId? branchId,
        DateTimeOffset registeredAt,
        string authoredPath,
        DateTimeOffset? deadline,
        Func<EventEnvelope, CancellationToken, Task> resumeAsync,
        long waitSequence,
        FiberId? fiberId,
        ScopeId? scopeId,
        CompiledSubscription? subscription = null)
    {
        ArgumentNullException.ThrowIfNull(eventContract);
        ArgumentException.ThrowIfNullOrWhiteSpace(authoredPath);
        ArgumentNullException.ThrowIfNull(resumeAsync);

        WaitId = WaitId.Parse(Guid.CreateVersion7().ToString());
        EventContract = eventContract;
        CorrelationId = correlationId;
        Subscription = subscription;
        BranchId = branchId;
        RegisteredAt = registeredAt;
        AuthoredPath = authoredPath;
        Deadline = deadline;
        ResumeAsync = resumeAsync;
        WaitSequence = waitSequence;
        FiberId = fiberId;
        ScopeId = scopeId;
    }

    internal WaitId WaitId { get; }

    internal WorkflowEventContract EventContract { get; }

    internal CorrelationId? CorrelationId { get; }

    internal CompiledSubscription? Subscription { get; }

    internal bool MatchingDuringRegistration { get; set; }

    internal EphemeralSubscriptionRouting.Delivery? Delivery { get; set; }

    internal BranchId? BranchId { get; }

    internal DateTimeOffset RegisteredAt { get; }

    internal string AuthoredPath { get; }

    internal DateTimeOffset? Deadline { get; }

    internal long WaitSequence { get; }

    internal FiberId? FiberId { get; }

    internal ScopeId? ScopeId { get; }

    private volatile string status = "Active";
    internal string Status => status;

    internal string Mode { get; } = "Resident";

    internal Func<EventEnvelope, CancellationToken, Task> ResumeAsync { get; }

    internal Action? ReleaseCorrelation { get; set; }

    private Action? cancelLoser;

    internal void SetCancelLoser(Action cancel)
    {
        ArgumentNullException.ThrowIfNull(cancel);

        cancelLoser = cancel;
    }

    internal void CancelLoser()
    {
        var cancel = cancelLoser;
        cancelLoser = null;
        cancel?.Invoke();
    }

    internal bool Matches(EventEnvelope envelope)
    {
        return Subscription is null && Status == "Active" &&
            EventContract.Equals(envelope.EventContract) &&
            envelope.CorrelationId.Equals(CorrelationId);
    }

    internal void MarkMatched()
    {
        status = "Matched";
    }

    internal bool EventCommitted { get; private set; }

    internal bool TimeoutCommitted { get; private set; }

    internal void MarkTimeoutCommitted()
    {
        TimeoutCommitted = true;
        // The losing event arm is irrevocable at this cut. Its reservation cannot
        // remain live through the next dispatch or be released again by a late tail.
        DischargeCorrelation();
    }

    internal void DischargeCorrelation()
    {
        var release = ReleaseCorrelation;
        ReleaseCorrelation = null;
        release?.Invoke();
    }

    internal void MarkEventCommitted() => EventCommitted = true;

    internal void MarkActive()
    {
        status = "Active";
    }

    internal EphemeralActiveWaitSnapshot ToSnapshot()
    {
        return new EphemeralActiveWaitSnapshot
        {
            WaitId = WaitId,
            EventContract = EventContract,
            CorrelationId = CorrelationId,
            SubscriptionName = Subscription?.Name,
            SubscriptionContracts = Subscription?.Contracts ?? [],
            RegisteredAt = RegisteredAt,
            AuthoredPath = AuthoredPath,
            Deadline = Deadline,
            BranchId = BranchId?.ToString(),
            Status = Status,
            Mode = Mode,
            WaitSequence = WaitSequence,
            FiberId = FiberId,
            ScopeId = ScopeId
        };
    }
}
