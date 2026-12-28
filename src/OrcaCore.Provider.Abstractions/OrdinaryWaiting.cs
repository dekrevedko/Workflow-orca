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
    internal bool Exhausted => Elapsed.Elapsed >= Duration;
}

internal enum OrdinaryBlock { Capacity, Class, Window, Predecessor, Visit }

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

internal sealed partial class InstanceAuthority
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<Guid, OrdinaryWait>? OrdinaryWaits { get; set; }

    // Transaction-local effects. A return and the next head's due mark commit together.
    internal List<Guid>? RemovedWaits { get; private set; }
    internal List<OrdinaryAdmission>? ReleasedResources { get; private set; }
    private void WakeOrdinary(OrdinaryAdmission request) => (ReleasedResources ??= []).Add(request);

    private void RemoveOrdinaryWaits(Guid[]? retained)
    {
        if (OrdinaryWaits is null) return;
        foreach (var (id, wait) in OrdinaryWaits)
        {
            if (retained?.Contains(id) == true) continue;
            OrdinaryWaits.Remove(id);
            (RemovedWaits ??= []).Add(id);
            WakeOrdinary(wait.Request);
        }
        if (OrdinaryWaits.Count == 0) OrdinaryWaits = null;
    }

    internal void ClearWaitEffects()
    {
        ReleasedResources = null;
        RemovedWaits = null;
    }
}
