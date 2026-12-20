namespace OrcaCore.Abstractions.Providers;

/// <summary>Inspects or repairs one generation of one accepted obligation in a single application store.</summary>
public interface IWorkflowDeadLetterStore
{
    Task<DeadLetterPage> QueryAsync(DeadLetterQuery query, CancellationToken token = default);
    Task<DeadLetter?> GetAsync(Guid episodeId, bool includeProtected = false, CancellationToken token = default);
    Task<DeadLetterResult> RedriveAsync(DeadLetterCommand command, CancellationToken token = default);
    Task<DeadLetterResult> ResolveAsync(DeadLetterCommand command, CancellationToken token = default);
}

public enum DeadLetterDirection { Inbox, Outbox }
public enum DeadLetterStatus { Open, Redriven, Resolved }
public enum DeadLetterOutcome { Redriven, Resolved, Conflict, Ineligible, Full, Busy, Unsafe, Denied, Read }

[Flags]
public enum DeadLetterPermission { None = 0, Metadata = 1, Protected = 2, Redrive = 4, Resolve = 8 }

/// <summary>
/// Registered by the operator host. Derive actor and application store from the authenticated session on
/// every call. Supply transport proof only after independent verification against the named publication.
/// An unconfigured host denies all operations.
/// </summary>
public interface IDeadLetterAuthorization
{
    ValueTask<DeadLetterAccess?> AuthorizeAsync(Guid store, DeadLetterPermission permission, Guid? episodeId,
        CancellationToken token);
}

public sealed record DeadLetterAccess(Guid Store, string Actor, DeadLetterPermission Permissions,
    DeadLetterResendEvidence? Resend = null);

/// <summary>Trusted transport evidence, scoped to this exact episode and destination.</summary>
public sealed record DeadLetterResendEvidence(Guid EpisodeId, string Destination, string Reference,
    DateTimeOffset ValidUntil, bool DeduplicatesDelayedSends, bool PriorSendersFenced, bool NoPriorEffect);

public sealed record DeadLetterQuery(int Limit = 50, string? Cursor = null, DeadLetterDirection? Direction = null,
    DeadLetterStatus? Status = null, string? Reason = null, int? Version = null, Guid? Target = null, string? EventId = null);

public sealed record DeadLetterPage(IReadOnlyList<DeadLetter> Items, string? NextCursor);

/// <summary>Use a fresh request ID for a new decision. Retry the same command after an ambiguous commit.</summary>
public sealed record DeadLetterCommand(Guid RequestId, Guid Store, Guid EpisodeId, string DeliveryId,
    long Generation, long ExpectedRevision, string Reason);

public sealed record DeadLetterResult(DeadLetterOutcome Outcome, long? Revision);

/// <summary>Original failure and current disposition. Protected bytes and detail require a separate grant.</summary>
public sealed record DeadLetter(Guid Store, Guid Id, string DeliveryId, long Generation, long Revision,
    DeadLetterDirection Direction, DeadLetterStatus Status, string EventId, int Version, Guid? Target,
    Guid? Producer, string Reason, int Failures, int Attempts, DateTimeOffset FailedAt, DateTimeOffset? FirstFailureAt,
    DateTimeOffset? ClosedAt, bool ClosureOnly, bool MayHaveSent, string? Destination, string? Resolution,
    byte[]? Payload, string? Detail);
