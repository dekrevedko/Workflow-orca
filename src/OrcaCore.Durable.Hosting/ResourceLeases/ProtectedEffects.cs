using OrcaCore.Engine.Durable.Definitions;

namespace OrcaCore.Hosting.ResourceLeases;

/// <summary>Identifies a trusted integration, its protocol and its immutable evidence policy.</summary>
public sealed record ProtectedEffectIssuer(string Name, int Version, string Digest)
{
    internal ProtectedIssuer ToInternal() => new(Name, Version, Digest);
}

/// <summary>
/// Register this singleton on every host declaring the workflow. A validator identifies
/// external work that must be proven terminal after a wait. Scope by definition and version
/// together, and optionally by exact compiled path, or cover all protected uses of the type.
/// </summary>
public sealed record ProtectedEffectPolicy(Type Step, ProtectedEffectIssuer Issuer, Type? TerminalValidator = null,
    string? Path = null, DefinitionId? Definition = null, DefinitionVersion? Version = null)
{
    internal ProtectedStepDeclaration ToInternal() =>
        new(Step, Issuer.ToInternal(), TerminalValidator, Path, Definition?.Value, Version?.Value);
}

/// <summary>Rejection and rollback certify that no work escaped on any channel.</summary>
public enum ProtectedEffectVerdict { Rejected = 1, RolledBack, Accepted, Terminal }

/// <summary>
/// An authenticated record of this dispatch. For external work, identify the actual job
/// incarnation. A terminal observation must also identify its original submission.
/// </summary>
public sealed record ProtectedEffectEvidence(ProtectedEffectIssuer Issuer, Guid Correlation, string OccurrenceDigest,
    ProtectedEffectVerdict Verdict, string Id, string Reference, string? ExternalIncarnation = null,
    Guid? SubmissionCorrelation = null);

/// <summary>
/// Lookup key and reported disposition. A failure needs rejection or rollback proof.
/// A successful submission needs acceptance. A query with a prior submission needs terminal proof.
/// </summary>
public sealed record ProtectedEffectQuery(Guid Correlation, string OccurrenceDigest, bool Failed,
    ProtectedEffectEvidence? Submission)
{
    /// <summary>
    /// Opaque lookup key for the integration to record during the protected call.
    /// This key grants no authority and is never proof of an effect by itself.
    /// </summary>
    public static Guid CurrentCorrelation => ProtectedEffectScope.Correlation;
}

/// <summary>
/// Register as a singleton only on workers trusted to run this policy. Authenticate the
/// durable source independently of author results and events. Reads must be bounded,
/// idempotent and side-effect free. Return null if the disposition cannot be verified.
/// </summary>
public interface IProtectedEffectReader
{
    ProtectedEffectIssuer Issuer { get; }
    ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken cancellationToken);
}

internal sealed class ProtectedEffectReaderAdapter(IProtectedEffectReader reader) : IProtectedEffectSource
{
    public ProtectedIssuer Issuer { get; } = reader.Issuer.ToInternal();

    public async ValueTask<ProtectedEffectReceipt?> ReadAsync(ProtectedEffectLookup lookup, CancellationToken token)
    {
        var submission = lookup.Submission is { } job
            ? new ProtectedEffectEvidence(new(job.Issuer, job.Version, job.PolicyDigest), job.Dispatch.Correlation,
                job.Dispatch.OccurrenceDigest, ProtectedEffectVerdict.Accepted, job.EvidenceId!, job.Reference!,
                job.ExternalIncarnation)
            : null;
        var query = new ProtectedEffectQuery(lookup.Dispatch.Correlation, lookup.Dispatch.OccurrenceDigest,
            lookup.Failed, submission);
        if (await reader.ReadAsync(query, token).ConfigureAwait(false) is not { } record) return null;
        var verdict = record.Verdict switch
        {
            ProtectedEffectVerdict.Rejected => ProtectedVerdict.Rejected,
            ProtectedEffectVerdict.RolledBack => ProtectedVerdict.RolledBack,
            ProtectedEffectVerdict.Accepted => ProtectedVerdict.Accepted,
            ProtectedEffectVerdict.Terminal => ProtectedVerdict.Terminal,
            _ => throw new InvalidDataException("Unknown protected effect verdict.")
        };
        return new(record.Issuer.ToInternal(), record.Correlation, record.OccurrenceDigest, verdict, record.Id,
            record.Reference, record.ExternalIncarnation, record.SubmissionCorrelation);
    }
}
