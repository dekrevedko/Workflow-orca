using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyAuthority
{
    private static async Task<Dictionary<Guid, InstanceAuthority>> ReadAsync(
        OfflineStore store, Guid incarnation, StateSnapshot state, CancellationToken token)
    {
        var checkpoints = state.Checkpoints.ToDictionary(c => c.InstanceId.Value);
        var rows = new Dictionary<Guid, InstanceAuthority>();
        var leases = new Dictionary<(Guid, string), LeaseAnchor>();
        try
        {
            await using (var command = store.Command($"""
                select instance_id,payload,recover_at from {store.Prefix}orcacore_instance_authority order by instance_id
                """))
            await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var id = reader.GetGuid(0);
                    Require(id != Guid.Empty && !reader.IsDBNull(1), "authority identity");
                    using var raw = JsonDocument.Parse(reader.GetString(1), Strict);
                    var row = raw.RootElement.Deserialize(AuthorityType);
                    Require(row is not null && row.Instance == id && row.Store == incarnation && rows.TryAdd(id, row)
                        && JsonElement.DeepEquals(raw.RootElement, JsonSerializer.SerializeToElement(row, AuthorityType)),
                        "authority payload or binding");
                    Require(row.Epoch >= 0 && row.ControlRevision >= 0 && Enum.IsDefined(row.Control) &&
                        row.Activity is not null && row.Settlements is not null && row.DispositionReceipts is not null &&
                        row.PendingConfirmations is not null && row.SettlementHistory is not null, "authority state");
                    var wake = reader.IsDBNull(2) ? (DateTimeOffset?)null : reader.GetDateTimeOffset(2);
                    Require(wake == row.NextRecoveryAt, "recovery index");
                    CheckDispatches(row);
                    if (row.Purged) CheckTombstone(row, state);
                    else CheckCheckpoint(row, checkpoints.GetValueOrDefault(id), leases);
                }
            }
            foreach (var id in state.Streams.Select(s => s.InstanceId.Value).Concat(checkpoints.Keys))
                Require(rows.TryGetValue(id, out var row) && !row.Purged, "missing workflow authority");
            await CheckGovernanceAsync(store, rows, leases, state, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException or KeyNotFoundException
            or InvalidOperationException or OverflowException or NullReferenceException)
        {
            throw new InvalidDataException("Invalid SQL Server conversion authority evidence.", e);
        }
        return rows;
    }

    private static void CheckDispatches(InstanceAuthority row)
    {
        bool Valid(ExecutionGrant grant) => grant.Instance == row.Instance && grant.Store != Guid.Empty &&
            grant.Boot != Guid.Empty && grant.Epoch > 0 && grant.Epoch <= row.Epoch &&
            (grant.Store == row.Store || grant.Epoch < row.Epoch) && grant.Revision > 0 &&
            grant.ControlRevision >= 0 && grant.ControlRevision <= row.ControlRevision && Enum.IsDefined(grant.Control);
        if (row.Current is { } grant)
            Require(Valid(grant) && grant.Store == row.Store && grant.Epoch == row.Epoch &&
                grant.ControlRevision == row.ControlRevision && row.Until != default, "current execution grant");
        foreach (var (key, activity) in row.Activity)
        {
            // Neither the heartbeat deadline nor the writer fence is evidence of a
            // physical return. Never mint a replacement receipt during conversion.
            var call = activity.Dispatch;
            Require(key != Guid.Empty && key == call.Id && Valid(call.Grant) && !string.IsNullOrWhiteSpace(call.Operation)
                && call.Generation >= 0 && call.Attempt > 0 && activity.Returned is { } returned && returned <= row.Floor
                && !(activity.AdmittedAt > returned), "unresolved or inconsistent activity");
        }
        if (row.Attempts is null) return;
        foreach (var (operation, attempt) in row.Attempts)
        {
            Require(!string.IsNullOrWhiteSpace(operation) && attempt.Ordinal > 0 && attempt.Generation >= 0 &&
                (attempt.LastProtectedDispatch is not null) == (attempt.DispatchAdmitted == true), "attempt position");
            if (attempt.LastProtectedDispatch is { } last)
                Require(last.Protected && last.Generation == attempt.Generation && last.Attempt == attempt.Ordinal &&
                    last.Operation == operation && last.Deadline == attempt.Deadline &&
                    row.Activity.TryGetValue(last.Id, out var recorded) && recorded.Dispatch == last, "protected return");
            else
                Require(!row.Activity.Values.Any(a => a.Dispatch.Protected && a.Dispatch.Operation == operation &&
                    a.Dispatch.Generation == attempt.Generation && a.Dispatch.Attempt == attempt.Ordinal),
                    "missing protected dispatch");
        }
    }

    private static void CheckTombstone(InstanceAuthority row, StateSnapshot state)
    {
        // Retire removes the workflow, but the historical checkpoint fingerprint,
        // dispatch returns and disposition receipts remain on the authority row.
        var id = row.Instance;
        Require(row.Current is null && row.Activation is null && row.RecoverAt is null &&
            row.Control == InstanceControl.None && row.AwaitingReleaseAt is null && !row.PendingFailure &&
            !row.Reserved && !row.CleanupPending && !row.DrivePending && row.EvidenceCheckAt is null &&
            row.PendingConfirmations.Count == 0 && row.Settlements.Count == 0 && (row.Epoch == 0 || row.Terminal) &&
            (row.ProtectedHead is null || row.Terminal && row.Epoch > 0 && row.ProtectedHead.Version > 0 &&
                row.ProtectedHead.Digest is { Length: 64 } hash && hash.Any(c => c != '0') &&
                hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')) &&
            !state.Recovery.Protects(id) && !state.Summaries.Any(s => s.InstanceId.Value == id) &&
            !state.Subscriptions.Any(s => s.Instance.Value == id) && !state.Outbox.Any(o => o.InstanceId.Value == id) &&
            !state.Timers.Any(t => t.Request.InstanceId.Value == id) &&
            !state.Inbox.Concat(state.DefinitionFanoutTargets).Any(i =>
                i.InstanceId?.Value == id && i.State == InboxRecordState.Received), "purged authority");
    }

    private static void CheckCheckpoint(InstanceAuthority row, CheckpointWrite? checkpoint,
        Dictionary<(Guid, string), LeaseAnchor> leases)
    {
        Require(row.Reserved == (checkpoint?.RuntimeState.ActiveResourceTickets.Count > 0), "ticket reservation");
        var envelope = checkpoint?.ContentType == DurableExecutionEnvelopeV2.ContentType
            ? DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload) : null;
        var obligations = envelope?.OwnedObligations ?? [];
        var required = envelope?.PlanBinding.ProtectedPolicyDigest is not null ||
            obligations.Any(o => o.Kind == DurableOwnedObligationKind.Resource && o.ProtectionToken is not null);
        Require(required == (row.ProtectedHead is not null) &&
            (row.ProtectedHead is null || checkpoint is not null && row.ProtectedHead.Matches(checkpoint)) &&
            (envelope is null || envelope.InstanceId.Value == row.Instance), "protected checkpoint");
        if (required)
        {
            foreach (var fiber in envelope!.Fibers.Where(f => f.AttemptInFlight && f.LogicalOperationKey is not null))
            {
                var position = row.Attempts?.GetValueOrDefault(fiber.LogicalOperationKey!);
                Require(position is not null && position.Generation == envelope.ContinueAsNewGeneration &&
                    position.Ordinal == Math.Max(1, fiber.RetryAttempt) && position.Deadline == fiber.TimeoutDeadline
                    && !position.AwaitingRetry, "checkpoint attempt");
            }
        }
        var intents = new HashSet<Guid>();
        foreach (var obligation in obligations)
        {
            if (obligation.Kind == DurableOwnedObligationKind.Resource && obligation.ProtectionToken is { } token)
                Require(!string.IsNullOrWhiteSpace(token) && leases.TryAdd((row.Instance, token),
                    new(row, checkpoint!, envelope!.ContinueAsNewGeneration, obligation)), "duplicate protected lease");
            if (obligation.ProtectedEffects is { } history)
            {
                CheckEffects(history);
                foreach (var observation in history.Observations)
                {
                    var proof = observation.Dispatch;
                    var dispatch = row.Activity.GetValueOrDefault(proof.DispatchId)?.Dispatch;
                    Require(dispatch is { Protected: true } && dispatch.Grant.Store == proof.Store &&
                        dispatch.Grant.Boot == proof.Boot && dispatch.Grant.Epoch == proof.Epoch &&
                        dispatch.Grant.Revision == proof.Revision && dispatch.Grant.ControlRevision == proof.ControlRevision &&
                        dispatch.EvidenceCorrelation == proof.Correlation && dispatch.Operation == proof.Operation &&
                        dispatch.Attempt == proof.Ordinal && dispatch.Deadline == proof.Deadline, "protected observation");
                }
            }
            if (obligation.Settlement is not { } intent) continue;
            Require(intent.IntentId != Guid.Empty && intents.Add(intent.IntentId) && intent.Store != Guid.Empty &&
                intent.Generation == envelope!.ContinueAsNewGeneration &&
                row.Settlements.TryGetValue(intent.IntentId, out var duty) && duty.Store == intent.Store &&
                duty.Revision >= 0 && row.SettlementHistory.Any(audit => audit.Intent == intent.IntentId &&
                    audit.To == duty.Revision), "settlement proof");
        }
        Require(intents.SetEquals(row.Settlements.Keys) &&
            row.PendingConfirmations.All(token => row.DispositionReceipts.ContainsKey(token) &&
                obligations.Any(o => o.ProtectionToken == token && o.LeasePhase == "Quarantined")),
            "settlement or pending confirmation");
    }

    private static void CheckEffects(DurableProtectedEffectHistory history)
    {
        Require(history.PendingExternalWork is { Length: 0 } && history.Observations is not null,
            "unresolved protected effects");
        var receipts = new Dictionary<(string Issuer, int Version, string Policy, string Id), DurableProtectedObservation>();
        var accepted = new Dictionary<Guid, DurableProtectedObservation>();
        foreach (var observation in history.Observations)
        {
            if (observation.EvidenceId is { } id)
            {
                var key = (observation.Issuer, observation.Version, observation.PolicyDigest, id);
                Require(!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(observation.Reference) &&
                    (receipts.TryAdd(key, observation) || receipts[key] == observation), "conflicting protected evidence");
            }
            switch (observation.Verdict)
            {
                case "Accepted":
                    Require(observation.EvidenceId is not null && !string.IsNullOrWhiteSpace(observation.ExternalIncarnation)
                        && !string.IsNullOrWhiteSpace(observation.ValidationPath) && observation.Dispatch.Correlation != Guid.Empty
                        && accepted.TryAdd(observation.Dispatch.Correlation, observation), "protected submission");
                    break;
                case "Terminal":
                    Require(observation.EvidenceId is not null && observation.SubmissionCorrelation is { } correlation &&
                        accepted.Remove(correlation, out var job) && job.Issuer == observation.Issuer &&
                        job.Version == observation.Version && job.PolicyDigest == observation.PolicyDigest &&
                        job.ExternalIncarnation == observation.ExternalIncarnation, "protected completion");
                    break;
                case "Completed" or "Rejected" or "RolledBack" or "Uncertain":
                    break;
                default: throw new InvalidDataException("Unknown protected effect verdict.");
            }
        }
        Require(accepted.Count == 0, "missing protected completion");
    }
}
