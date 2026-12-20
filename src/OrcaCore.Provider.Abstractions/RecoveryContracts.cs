namespace OrcaCore.Abstractions.Providers;

internal interface IDeadLetterBackend
{
    Task<RecoveryResponse> ExecuteRecoveryAsync(RecoveryRequest request, CancellationToken token);
}

internal interface IExternalDispatchGuard
{
    Task<bool> BeginSendAsync(OutboxWrite claim, string? destination, CancellationToken token);
}

internal sealed record InboxFailureProof(Guid? Target, string? WaitId, long? WaitSequence,
    long Generation, long Revision, long AcceptanceSequence);

internal sealed class InboxFailureScope : IDisposable
{
    private static readonly AsyncLocal<InboxFailureProof?> Slot = new();
    private readonly InboxFailureProof? previous = Slot.Value;

    internal InboxFailureScope(InboxRecord row, WorkflowProjectionSnapshot? target = null,
        WorkflowProjectionActiveWaitSnapshot? wait = null) => Slot.Value =
        new(target?.InstanceId.Value ?? row.InstanceId?.Value, wait?.WaitId.ToString(), wait?.WaitSequence,
            row.Generation, row.Revision, row.AcceptanceSequence);

    internal static InboxFailureProof? Current => Slot.Value;
    public void Dispose() => Slot.Value = previous;
}

internal enum RepairDecision { Applied, Conflict, Ineligible, Full, Busy, Unsafe }

internal sealed record RecoveryPage(int Limit, DeadLetterDirection? Direction, DeadLetterStatus? Status,
    string? Reason, int? Version, Guid? Target, string? EventId, DateTimeOffset? AfterTime, Guid? AfterId);

internal sealed record RecoveryRequest(Guid RequestId, Guid? EpisodeId, Guid Scope, string Actor, bool Authorized,
    bool Redrive, bool Protected, RecoveryPage? Page, DeadLetterCommand? Command, DeadLetterResendEvidence? Evidence)
{
    internal bool IsCommand => Command is not null;
}

internal sealed record RecoveryResponse(DeadLetterResult Result, DeadLetter[]? Items = null)
{
    internal RecoveryStatistic[] Statistics { get; init; } = [];
}

internal sealed record RecoveryStatistic(DeadLetterDirection Direction, DeadLetterStatus Status, long Count,
    DateTimeOffset? Oldest, DateTimeOffset Observed, string Reason);

internal sealed record FailureEpisode
{
    public required Guid Id { get; init; }
    public required string DeliveryId { get; init; }
    public required string EventId { get; init; }
    public required string Reason { get; init; }
    public required DateTimeOffset FailedAt { get; init; }
    public long Generation { get; init; }
    public long Revision { get; init; }
    public long DeliveryRevision { get; init; }
    public Guid? Target { get; init; }
    public Guid? Producer { get; init; }
    public Guid? Publication { get; init; }
    public DeadLetterStatus Status { get; init; }
    public DeadLetterDirection Direction { get; init; }
    public int Version { get; init; }
    public int Failures { get; init; }
    public int Attempts { get; init; }
    public bool ClosureOnly { get; init; }
    public bool MayHaveSent { get; init; }
    public DateTimeOffset? FirstFailureAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
    public string? Destination { get; init; }
    public string? Resolution { get; init; }
    public string? Detail { get; init; }
    public byte[]? Payload { get; init; }
    public string? Fingerprint { get; init; }
    public string? Binding { get; init; }
    public string? WaitId { get; init; }
    public long? WaitSequence { get; init; }
    public string? Schema { get; init; }
    public string? Contract { get; init; }
    public string? Correlation { get; init; }
    public string? Cause { get; init; }
    public string? Route { get; init; }
    public long Order { get; init; }
    public string? SafetyReference { get; init; }
    public DateTimeOffset? SafetyUntil { get; init; }
    public int Limit { get; init; }

    internal DeadLetter View(Guid store, bool sensitive) => new(store, Id, DeliveryId, Generation, Revision, Direction,
        Status, EventId, Version, Target, Producer, Reason, Failures, Attempts, FailedAt, FirstFailureAt, ClosedAt,
        ClosureOnly, MayHaveSent, Destination, sensitive ? Resolution : null,
        sensitive ? Payload?.ToArray() : null, sensitive ? Detail : null);
}

internal sealed record RecoveryReceipt(Guid RequestId, string Actor, bool Redrive, DeadLetterCommand Command, DeadLetterResult Result);

internal sealed record RecoveryAudit(Guid Id, Guid RequestId, DateTimeOffset At, string Actor, string Operation,
    Guid? EpisodeId, string? DeliveryId, long? ExpectedRevision, long? ResultingRevision, string Outcome, string? Reason, Guid? Store = null);
