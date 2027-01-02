using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OrcaCore.Abstractions.Providers;

// Only stores committing receipt, grant and workflow head in the same transaction opt in.
internal interface IOrdinaryAdmissionStore : IInstanceAuthorityStore;

// Revision pins the entire host profile. Class and ClassLimit describe this occurrence.
internal sealed record OrdinaryPolicy(string Name, int? Ceiling, int? Starts, TimeSpan Window,
    bool PerLane, string? Class, int? ClassLimit, string Revision)
{
    // Only the capability travels with a host-local dispatch. Numerical
    // allowances and lane identity never belong to the shared budget.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Local { get; init; }

    // Finite class domain, pinned with the profile. One indexed seek per
    // configured class avoids a scan of every request on a hot resource.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueClasses { get; init; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Revision) ||
            Ceiling is <= 0 || Starts is <= 0 || !Local && Ceiling is null && Starts is null ||
            Local && (Ceiling is not null || Starts is not null || ClassLimit is not null || QueueClasses is not null) ||
            Starts.HasValue && (Window <= TimeSpan.Zero || Window == TimeSpan.MaxValue) ||
            !Local && PerLane && (Ceiling is null || Starts is null) ||
            ClassLimit is <= 0 || ClassLimit is not null && (Class is null || Ceiling is null || ClassLimit > Ceiling))
            throw new InvalidDataException("Invalid ordinary admission profile.");
    }
}

internal sealed record OrdinaryAdmission(OrdinaryPolicy Policy, string Partition, string Occurrence,
    string Instruction, PhysicalDispatch Dispatch)
{
    internal byte[] Key => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new[] { Partition, Policy.Name }, OrdinaryJson.Default.StringArray));

    internal OrdinaryReceipt Receipt(ProviderCommitBatch batch) => new(this, batch.ExpectedVersion.Value,
        ProtectedPosition.From(batch.Checkpoint!));

    internal bool Matches(ProviderCommitBatch batch, InstanceAuthority row, DateTimeOffset now)
    {
        Policy.Validate();
        var entry = Dispatch;
        if (entry.Id == Guid.Empty || entry.Protected || entry.EvidenceCorrelation is not null ||
            entry.Attempt <= 0 || string.IsNullOrEmpty(entry.Operation) || string.IsNullOrEmpty(Occurrence) ||
            string.IsNullOrEmpty(Instruction) || string.IsNullOrEmpty(Partition) || batch.Owner != entry.Grant ||
            row.Instance != batch.StreamId.InstanceId.Value || row.Partition != Partition ||
            batch.Checkpoint is not { } checkpoint || checkpoint.InstanceId != batch.StreamId.InstanceId ||
            batch.OwnerDecision is not null || batch.OwnerFailureElected || batch.OwnerDeadline <= now ||
            batch.Events.Any(e => e is global::OrcaCore.Abstractions.Durable.WorkflowCompletedEvent
                or global::OrcaCore.Abstractions.Durable.WorkflowTerminalEvent
                or global::OrcaCore.Abstractions.Durable.WorkflowCancellationRequestedEvent) ||
            row.Activity.ContainsKey(entry.Id) || row.Control != InstanceControl.None || row.Terminal ||
            row.PendingFailure || row.EvidenceCheckAt is not null || row.WorkflowDeadline <= now ||
            entry.Deadline <= now || !row.Owns(entry.Grant, now) ||
            batch.OwnerCurrentAttempts?.GetValueOrDefault(entry.Operation) !=
                new AttemptPosition(entry.Generation, entry.Attempt, entry.Deadline)) return false;

        var prior = row.Attempts?.GetValueOrDefault(entry.Operation);
        return prior is null || prior.Generation != entry.Generation ||
            (prior.AwaitingRetry ? entry.Attempt == prior.Ordinal + 1 :
                entry.Attempt == prior.Ordinal && entry.Deadline == prior.Deadline);
    }
}

internal sealed record OrdinaryReceipt(OrdinaryAdmission Admission, long ExpectedVersion, ProtectedPosition Checkpoint);
internal sealed record OrdinaryPermit(PhysicalDispatch Dispatch, string? Class, int Lane);
internal sealed record OrdinaryCharge(DateTimeOffset At, int Lane);

internal sealed record OrdinaryBudget(Guid Store, string Partition, OrdinaryPolicy Profile,
    long Revision, DateTimeOffset Floor, int NextLane, OrdinaryPermit[] Active, OrdinaryCharge[] Charges)
{
    internal static OrdinaryBudget Empty(OrdinaryAdmission request) =>
        new(request.Dispatch.Grant.Store, request.Partition, request.Policy with { Class = null, ClassLimit = null },
            0, default, 0, [], []);

    internal Guid[] Owners(Guid candidate) =>
        Active.Select(x => x.Dispatch.Grant.Instance).Append(candidate).Distinct().Order().ToArray();

    internal OrdinaryBudget? Prepare(ProviderCommitBatch batch, IReadOnlyDictionary<Guid, InstanceAuthority> owners,
        DateTimeOffset sampled, IEnumerable<OrdinaryHead> heads, out OrdinaryWait? parked)
    {
        parked = null;
        var request = batch.Ordinary!;
        var policy = request.Policy;
        var owner = owners[batch.StreamId.InstanceId.Value];
        if (policy.Local || Store != owner.Store || Partition != request.Partition ||
            Profile != (policy with { Class = null, ClassLimit = null })) return null;
        var now = owners.Values.Aggregate(sampled > Floor ? sampled : Floor,
            (time, row) => row.Floor > time ? row.Floor : time);
        if (!request.Matches(batch, owner, now)) return null;

        List<OrdinaryPermit> live = [];
        foreach (var permit in Active)
        {
            var dispatch = permit.Dispatch;
            var row = owners[dispatch.Grant.Instance];
            if (row.Store != Store || row.Partition != Partition ||
                !row.Activity.TryGetValue(dispatch.Id, out var evidence) || evidence.Dispatch != dispatch ||
                evidence.Ordinary?.Admission is not { } source || source.Dispatch != dispatch ||
                source.Policy.Name != policy.Name || source.Policy.Revision != policy.Revision ||
                source.Policy.Class != permit.Class || source.Partition != Partition ||
                evidence.AdmittedAt is null || evidence.Until <= evidence.AdmittedAt)
                throw new InvalidDataException("Missing or inconsistent ordinary dispatch evidence.");
            if (evidence.Returned is null && evidence.OrdinaryUntil > now) live.Add(permit);
        }

        var waiting = batch.Parking is { } option ? owner.OrdinaryWaits?.GetValueOrDefault(option.Id) : null;
        // A fresh marker is the proposal ID. A resumed marker must still be
        // owned by this exact occurrence under the authority lock.
        if (waiting is not null ? !waiting.Matches(request) :
            batch.Parking is { } resume && resume.Id != request.Dispatch.Id) return null;
        var candidates = heads as IReadOnlyCollection<OrdinaryHead> ?? heads.ToArray();
        var first = candidates.Where(h => h.Limit is null ||
            live.Count(x => OrdinaryWait.ClassKey(x.Class).AsSpan().SequenceEqual(h.ClassKey)) < h.Limit)
            .MinBy(h => h.Sequence);
        var charges = Charges.Where(x => now - x.At < policy.Window).ToList();
        var lane = 0;
        if (policy.PerLane)
        {
            var count = policy.Ceiling!.Value;
            var occupied = live.Select(x => x.Lane).ToHashSet();
            var spent = charges.GroupBy(x => x.Lane).ToDictionary(group => group.Key, group => group.Count());
            lane = Enumerable.Range(0, count).Select(i => (int)(((long)NextLane + i) % count) + 1)
                .FirstOrDefault(index => !occupied.Contains(index) && spent.GetValueOrDefault(index) < policy.Starts);
        }
        var blocked = live.Count >= policy.Ceiling ? OrdinaryBlock.Capacity :
            live.Count(x => x.Class == policy.Class) >= policy.ClassLimit ? OrdinaryBlock.Class :
            (policy.PerLane ? lane == 0 : charges.Count >= policy.Starts) ? OrdinaryBlock.Window :
            first is not null && (waiting is null || first.Sequence < waiting.Sequence) ? OrdinaryBlock.Predecessor :
            batch.Parking?.Visit?.Exhausted == true ? OrdinaryBlock.Visit : (OrdinaryBlock?)null;
        if (blocked is { } reason)
        {
            if (batch.Parking is not { } alternative || policy.QueueClasses is null) return null;
            // A return can advance this estimate. Keep an independent recovery time
            // for a lost signal, expired holder or removed queue index entry.
            var due = reason == OrdinaryBlock.Visit ? now :
                reason == OrdinaryBlock.Predecessor ? now.AddSeconds(30) :
                live.Where(x => reason != OrdinaryBlock.Class || x.Class == policy.Class)
                    .Select(x => owners[x.Dispatch.Grant.Instance].Activity[x.Dispatch.Id].OrdinaryUntil)
                    // Keep the charge intact even when its expiry is beyond the provider calendar.
                    .Concat(charges.Select(x => policy.Window >= DateTimeOffset.MaxValue - x.At
                        ? DateTimeOffset.MaxValue : x.At + policy.Window)).Min();
            if (owner.Attempts?.GetValueOrDefault(request.Dispatch.Operation)?.Deadline is { } deadline && deadline < due)
                due = deadline;
            var sequence = checked(Revision + 1);
            parked = new(alternative.Id, request, waiting?.Sequence ?? sequence, now, due, reason, candidates.Count);
            return this with { Revision = sequence, Floor = now, Active = live.ToArray(), Charges = charges.ToArray() };
        }
        if (policy.Starts.HasValue) charges.Add(new(now, lane));
        if (policy.Ceiling.HasValue) live.Add(new(request.Dispatch, policy.Class, lane));
        return this with
        {
            Revision = checked(Revision + 1), Floor = now, Active = live.ToArray(), Charges = charges.ToArray(),
            NextLane = policy.PerLane ? lane % policy.Ceiling!.Value : 0
        };
    }

    // Only after the provider has accepted the matching append. No application code here.
    internal void Commit(ProviderCommitBatch batch, OrdinaryBudget previous,
        IReadOnlyDictionary<Guid, InstanceAuthority> owners)
    {
        var retained = Active.Select(x => (x.Dispatch.Grant.Instance, x.Dispatch.Id)).ToHashSet();
        foreach (var old in previous.Active)
        {
            var dispatch = old.Dispatch;
            if (retained.Contains((dispatch.Grant.Instance, dispatch.Id))) continue;
            var row = owners[dispatch.Grant.Instance];
            var evidence = row.Activity[dispatch.Id];
            if (evidence.Returned is null)
                row.Activity[dispatch.Id] = evidence with { OrdinaryExpired = true, Residual = true };
        }
        if (batch.Parked is not null) return;
        var request = batch.Ordinary!;
        var owner = owners[request.Dispatch.Grant.Instance];
        owner.RecordOrdinary(batch, request, Floor);
    }
}

internal sealed partial class InstanceAuthority
{
    internal void RecordOrdinary(ProviderCommitBatch batch, OrdinaryAdmission request, DateTimeOffset now)
    {
        if (!Admit(request.Dispatch, now))
            throw new InvalidOperationException("Ordinary dispatch no longer matches the authorized checkpoint.");
        var id = request.Dispatch.Id;
        Activity[id] = Activity[id] with { Ordinary = request.Receipt(batch) };
    }

    internal bool ResolveOrdinary(ProviderCommitBatch batch) =>
        batch.Ordinary is { } request && batch.Checkpoint is { } checkpoint &&
        batch.Owner == request.Dispatch.Grant && batch.StreamId.InstanceId.Value == Instance &&
        checkpoint.InstanceId == batch.StreamId.InstanceId && request.Dispatch.Grant.Store == Store && request.Dispatch.Grant.Instance == Instance &&
        Activity.TryGetValue(request.Dispatch.Id, out var evidence) && evidence.Dispatch == request.Dispatch &&
        evidence.Ordinary == request.Receipt(batch);

    internal bool ConfirmOrdinary(PhysicalDispatch dispatch, DateTimeOffset now)
    {
        if (!Owns(dispatch.Grant, now) || !IsCurrent(dispatch) || Control != InstanceControl.None ||
            Terminal || PendingFailure || WorkflowDeadline <= Floor || dispatch.Deadline <= Floor ||
            Activity[dispatch.Id] is not { Ordinary: not null, OrdinaryExpired: false,
                EntryConfirmed: false, FrozenUntil: null } evidence ||
            evidence.Ordinary.Admission.Dispatch != dispatch || evidence.OrdinaryUntil <= Floor) return false;
        Activity[dispatch.Id] = evidence with { EntryConfirmed = true };
        return true;
    }

    // Only the exact dispatch that lost its visit before entry can be retired.
    // Keep the authorization and rate charge, without inventing a body return.
    internal bool WithdrawUnentered(PhysicalDispatch dispatch, DateTimeOffset now, bool localVeto = false)
    {
        if (!Owns(dispatch.Grant, now) || !IsCurrent(dispatch) ||
            Activity[dispatch.Id] is not { Ordinary: { } receipt, OrdinaryExpired: false, FrozenUntil: null } evidence ||
            receipt.Admission.Dispatch != dispatch ||
            evidence.EntryConfirmed && !(localVeto && receipt.Admission.Policy.Local)) return false;
        // Preserve the database entry check even if the host vetoed invocation
        // while receiving that reply. No physical return is implied.
        Activity[dispatch.Id] = evidence with
        {
            FrozenUntil = Floor, OrdinaryExpired = true, Residual = true
        };
        WakeOrdinary(receipt.Admission);
        return true;
    }

    internal void FreezeOrdinary(Guid id)
    {
        if (Activity.TryGetValue(id, out var row) && row.Ordinary is not null && row.FrozenUntil is null)
            Activity[id] = row with { FrozenUntil = row.Until };
    }

    private void FreezeOrdinaryDispatches()
    {
        foreach (var id in Activity.Keys) FreezeOrdinary(id);
    }
}

[JsonSerializable(typeof(OrdinaryBudget))]
[JsonSerializable(typeof(string[]))]
internal sealed partial class OrdinaryJson : JsonSerializerContext;
