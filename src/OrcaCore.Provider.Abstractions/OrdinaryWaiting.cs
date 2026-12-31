using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using OrcaCore.Abstractions.Durable;

namespace OrcaCore.Abstractions.Providers;

internal sealed record OrdinaryParking(Guid Id, CheckpointWrite Checkpoint,
    IReadOnlyDictionary<string, AttemptPosition> Attempts, bool Continue,
    OrdinaryVisitBudget? Visit = null);

// Local scheduling time is only a veto. It never determines the provider's
// authoritative grant, wait time or rate window and is never persisted.
internal sealed record OrdinaryVisitBudget(System.Diagnostics.Stopwatch Elapsed, TimeSpan Duration)
{
    internal LocalAdmissionDecision? Local { get; init; }
    internal bool Exhausted => Elapsed.Elapsed >= Duration;
}

// A transient veto or reservation for one conditional append. Never serialized.
internal sealed record LocalAdmissionDecision(Guid Dispatch, OrdinaryBlock? Block, TimeSpan Recheck, long Sequence);

internal enum OrdinaryBlock { Capacity, Class, Window, Predecessor, Visit, Policy }

internal sealed record OrdinaryWait(Guid Id, OrdinaryAdmission Request, long Sequence,
    DateTimeOffset CheckedAt, DateTimeOffset Due, OrdinaryBlock Reason, int CompetingClasses)
{
    internal const string Prefix = "ordinary:";
    internal static Guid? Parse(string? marker) =>
        marker?.StartsWith(Prefix, StringComparison.Ordinal) == true &&
        Guid.TryParseExact(marker.AsSpan(Prefix.Length), "N", out var id) ? id : null;

    internal static byte[] ClassKey(string? name) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(name is null ? "" : ":" + name));

    internal OrdinaryHead Head => new(Id, Sequence, ClassKey(Request.Policy.Class), Request.Policy.ClassLimit);

    internal bool Matches(OrdinaryAdmission next) =>
        Request.Policy == next.Policy && Request.Partition == next.Partition &&
        Request.Occurrence == next.Occurrence && Request.Instruction == next.Instruction &&
        Request.Dispatch.Generation == next.Dispatch.Generation && Request.Dispatch.Attempt == next.Dispatch.Attempt &&
        Request.Dispatch.Operation == next.Dispatch.Operation && Request.Dispatch.Grant.Instance == next.Dispatch.Grant.Instance;

    internal ProviderCommitBatch Apply(ProviderCommitBatch batch)
    {
        var alternate = batch.Parking!;
        return batch with
        {
            Ordinary = null, Parking = null, Parked = this,
            WaitIds = [.. batch.WaitIds ?? [], Id],
            Checkpoint = alternate.Checkpoint,
            OwnerCurrentAttempts = alternate.Attempts,
            OwnerProtectedHead = batch.OwnerProtectedHead is null ? null : ProtectedPosition.From(alternate.Checkpoint),
            OutboxRecords = alternate.Continue ? batch.OutboxRecords :
                batch.OutboxRecords.Where(row => row.Kind != OutboxKinds.Continue).ToArray()
        };
    }
}

internal sealed record OrdinaryHead(Guid Id, long Sequence, byte[] ClassKey, int? Limit);

// Mutable only inside the provider transaction. The caller observes the
// result after commit. An unknown queue must still get a scheduler signal.
internal sealed class OrdinaryRelease
{
    internal List<OrdinaryAdmission> Requests { get; } = [];
    internal bool NeedsWake { get; set; } = true;
}

internal sealed partial class InstanceAuthority
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, OrdinaryWait>? OrdinaryWaits { get; set; }

    // Transaction-local effects. A return and the next head's due mark commit together.
    internal List<Guid>? RemovedWaits { get; private set; }
    internal OrdinaryRelease? ReleaseEffect { get; private set; }
    internal List<OrdinaryAdmission>? ReleasedResources => ReleaseEffect?.Requests;
    private void WakeOrdinary(OrdinaryAdmission request)
    {
        if (!request.Policy.Local) (ReleaseEffect ??= new()).Requests.Add(request);
    }

    // The existing authority recovery index includes the earliest intent due.
    // Local waits never join a distributed queue or lock a shared budget row.
    internal bool PrepareLocal(ref ProviderCommitBatch batch, DateTimeOffset sampled)
    {
        if (batch.Ordinary is not { Policy.Local: true } request)
            return batch.Parking?.Visit?.Local is null;
        if (batch.Parking is not { Visit.Local: { } decision } parking ||
            decision.Dispatch != request.Dispatch.Id || decision.Sequence <= 0 || decision.Recheck < TimeSpan.Zero)
            return false;
        var now = sampled > Floor ? sampled : Floor;
        if (!request.Matches(batch, this, now)) return false;
        var prior = OrdinaryWaits?.GetValueOrDefault(parking.Id);
        if (prior is null ? parking.Id != request.Dispatch.Id : !prior.Matches(request)) return false;
        var reason = parking.Visit.Exhausted ? OrdinaryBlock.Visit : decision.Block;
        if (reason is null) return true;

        var due = reason == OrdinaryBlock.Visit ? now : now.Add(decision.Recheck);
        if (Attempts?.GetValueOrDefault(request.Dispatch.Operation)?.Deadline is { } deadline && deadline < due)
            due = deadline;
        batch = new OrdinaryWait(parking.Id, request, decision.Sequence, now, due, reason.Value, 0).Apply(batch);
        return true;
    }

    private void RemoveOrdinaryWaits(Guid[]? retained)
    {
        if (OrdinaryWaits is null) return;
        foreach (var (id, wait) in OrdinaryWaits)
        {
            if (retained?.Contains(id) == true) continue;
            OrdinaryWaits.Remove(id);
            if (!wait.Request.Policy.Local) (RemovedWaits ??= []).Add(id);
            WakeOrdinary(wait.Request);
        }
        if (OrdinaryWaits.Count == 0) OrdinaryWaits = null;
    }

    internal void ClearWaitEffects()
    {
        ReleaseEffect = null;
        RemovedWaits = null;
    }
}
