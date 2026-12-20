namespace OrcaCore.Abstractions.Durable;

/// <summary>Immutable dispatch evidence stored with the owning lease and its exact ticket group.</summary>
public sealed record DurableProtectedDispatch(
    Guid Store, Guid Boot, long Epoch, long Revision, long ControlRevision, Guid DispatchId,
    Guid Correlation, string Operation, int Ordinal, DateTimeOffset? Deadline, string OccurrenceDigest);

public sealed record DurableProtectedObservation(
    DurableProtectedDispatch Dispatch, string Issuer, int Version, string PolicyDigest,
    string Verdict, string? EvidenceId, string? Reference, string? ExternalIncarnation,
    Guid? SubmissionCorrelation = null, string? ValidationPath = null);

/// <summary>Accepted work survives the step policy. Resolution never erases a previous observation.</summary>
public sealed record DurableProtectedEffectHistory(
    DurableProtectedObservation[] Observations,
    DurableProtectedObservation[] PendingExternalWork);
