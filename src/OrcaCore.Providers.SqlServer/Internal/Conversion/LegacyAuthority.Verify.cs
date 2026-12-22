using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyAuthority
{
    internal static async Task<byte[]> VerifyAsync(OfflineStore source, OfflineStore target, StateSnapshot original,
        Guid sourceStore, Guid freshStore, DateTimeOffset floor, RetirementProof proof, CancellationToken token)
    {
        var before = await ValidateAsync(source, target, original, sourceStore, freshStore, floor, proof, token).ConfigureAwait(false);
        var after = await ReadAsync(target, freshStore, original, token).ConfigureAwait(false);
        Require(before.Count == after.Count, "authority count");
        using var witness = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Include(string value) => witness.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
        Include(WorkflowRecord.Json(new { sourceStore, freshStore, floor, proof }));
        foreach (var (id, prior) in before)
        {
            Require(after.TryGetValue(id, out var current) && current.Current is null && current.Floor == floor &&
                current.Epoch == (prior.Epoch == 0 ? 0 : prior.Epoch + 1), "rotated owner");
            var owed = !prior.Purged && !prior.Terminal;
            Require(current.DrivePending == (prior.DrivePending || owed && prior.Current is not null), "driver obligation");
            var wake = !prior.Purged && prior.CleanupPending ||
                owed && (current.DrivePending || prior.Control != InstanceControl.None);
            Require(current.RecoverAt == (wake ? floor : prior.RecoverAt), "rotated recovery time");
            // Account for the allowed differences and compare every remaining
            // coordinate, including historical stores, protected receipts and audit.
            Include(JsonSerializer.Serialize(current, AuthorityType));
            current.Store = prior.Store;
            current.Current = prior.Current;
            current.Epoch = prior.Epoch;
            current.Floor = prior.Floor;
            current.DrivePending = prior.DrivePending;
            current.RecoverAt = prior.RecoverAt;
            Require(JsonSerializer.Serialize(current, AuthorityType) == JsonSerializer.Serialize(prior, AuthorityType),
                "changed historical evidence");
        }

        // Query physical columns and payload directly. Never rely on successful
        // restoration of the in-memory queue to attest the disappearance of a lease.
        var timers = original.Timers.ToDictionary(t => t.Request.TimerId.Value);
        var work = original.Outbox.ToDictionary(w => w.Write.OutboxRecordId.Value);
        await using var read = target.Command($"""
            select family,record_id,instance_id,payload_json,claimed_until,timer_attempt,state,attempt,generation
            from {target.Prefix}orcacore_workflow_records where family in ('timer','outbox') order by family,record_id
            """);
        await using var reader = await read.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            Require(!reader.IsDBNull(1) && !reader.IsDBNull(2) && reader.IsDBNull(4) && reader.IsDBNull(5),
                "retained or unidentified delivery claim");
            var id = reader.GetGuid(1);
            var owner = reader.GetGuid(2);
            var payload = reader.GetString(3);
            if (reader.GetString(0) == "timer")
            {
                Require(timers.Remove(id, out var old) && old.Request.InstanceId.Value == owner &&
                    reader.IsDBNull(6) && reader.IsDBNull(7) && reader.IsDBNull(8) &&
                    payload == WorkflowRecord.Json(new StoredTimerSchedule(old.Request)), "retired timer");
            }
            else
            {
                Require(work.Remove(id, out var old) && old.InstanceId.Value == owner &&
                    !reader.IsDBNull(6) && !reader.IsDBNull(7) && !reader.IsDBNull(8) &&
                    reader.GetInt32(7) == old.Write.DispatchAttempt && reader.GetInt64(8) == old.Write.Generation, "retired outbox");
                var state = old.State == OutboxRecordState.Claimed ? OutboxRecordState.Retryable : old.State;
                Require(reader.GetInt32(6) == (int)state &&
                    payload == WorkflowRecord.Json(old with { State = state, ClaimedUntil = null }), "outbox attempt or payload");
            }
            Include(payload);
        }
        Require(timers.Count + work.Count == 0, "missing timer or outbox");
        return witness.GetHashAndReset();
    }
}
