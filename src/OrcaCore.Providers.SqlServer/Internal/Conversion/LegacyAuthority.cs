using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal sealed record RetiredCapability(string Kind, Guid Id, string Identity, string Disposition, string Evidence);
internal sealed record RetirementProof(IReadOnlyList<RetiredCapability> Claims);

internal static partial class LegacyAuthority
{
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    private static readonly System.Text.Json.Serialization.Metadata.JsonTypeInfo<InstanceAuthority> AuthorityType =
        InstanceAuthorityJson.Default.InstanceAuthority;

    private static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool valid, string detail)
    {
        if (!valid) throw new InvalidDataException($"Invalid SQL Server conversion {detail}.");
    }

    private static async Task<Guid> StoreAsync(OfflineStore store, CancellationToken token)
    {
        await using var command = store.Command($"select incarnation from {store.Prefix}orcacore_execution_store where protocol=2");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid id && id != Guid.Empty
            ? id : throw new InvalidDataException("Missing conversion incarnation.");
    }

    internal static async Task<RetiredCapability[]> InventoryAsync(OfflineStore source, StateSnapshot original, CancellationToken token)
    {
        var store = await StoreAsync(source, token).ConfigureAwait(false);
        var rows = await ReadAsync(source, store, original, token).ConfigureAwait(false);
        return Inventory(original, store, rows);
    }

    internal static async Task<StateSnapshot> RotateAsync(OfflineStore source, OfflineStore target, StateSnapshot original,
        Guid sourceStore, Guid freshStore, DateTimeOffset floor, RetirementProof proof, CancellationToken token)
    {
        var rows = await ValidateAsync(source, target, original, sourceStore, freshStore, floor, proof, token).ConfigureAwait(false);
        foreach (var row in rows.Values)
        {
            row.Store = freshStore;
            row.Floor = floor;
            // Epoch zero means an unmanaged workflow. Advancing that sentinel would
            // silently change the contract of every future append for this stream.
            if (row.Epoch > 0) row.Epoch = checked(row.Epoch + 1);
            if (!row.Purged && !row.Terminal && row.Current is not null) row.DrivePending = true;
            if (!row.Purged && (row.CleanupPending || !row.Terminal && (row.DrivePending || row.Control != InstanceControl.None)))
                row.RecoverAt = floor;
            row.Current = null;
            await using var command = target.Command($"""
                insert {target.Prefix}orcacore_instance_authority(instance_id,payload,recover_at)
                values (@instance,@payload,@wake)
                """);
            command.Parameters.AddWithValue("@instance", row.Instance);
            command.Parameters.AddWithValue("@payload", JsonSerializer.Serialize(row, AuthorityType));
            command.Parameters.Add("@wake", System.Data.SqlDbType.DateTimeOffset).Value =
                (object?)row.NextRecoveryAt?.ToUniversalTime() ?? DBNull.Value;
            Require(await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1, "authority insert");
        }

        return Retire(original);
    }

    // Apply the provider's normal release transition. The outbox ordinal
    // remains a high-water mark and only a new claim can advance it.
    internal static StateSnapshot Retire(StateSnapshot original) =>
        original with
        {
            Timers = original.Timers.Select(t => t with { Attempt = null, ClaimedUntil = null }).ToArray(),
            Outbox = original.Outbox.Select(r => r.State == OutboxRecordState.Claimed
                ? r with { State = OutboxRecordState.Retryable, ClaimedUntil = null } : r).ToArray()
        };

    private static async Task<Dictionary<Guid, InstanceAuthority>> ValidateAsync(
        OfflineStore source, OfflineStore target, StateSnapshot original, Guid sourceStore, Guid freshStore,
        DateTimeOffset floor, RetirementProof proof, CancellationToken token)
    {
        Require(sourceStore != freshStore && floor != default && floor.Offset == TimeSpan.Zero &&
            floor < DateTimeOffset.MaxValue.AddMinutes(-1) &&
            await StoreAsync(source, token).ConfigureAwait(false) == sourceStore &&
            await StoreAsync(target, token).ConfigureAwait(false) == freshStore, "rotation coordinates");
        var rows = await ReadAsync(source, sourceStore, original, token).ConfigureAwait(false);
        Require(rows.Values.All(r => r.Floor <= floor && r.Epoch < long.MaxValue - 1), "authority floor or epoch");
        var inventory = Inventory(original, sourceStore, rows);
        Require(proof?.Claims is not null && proof.Claims.Count == inventory.Length, "retirement coverage");
        var missing = inventory.ToHashSet();
        foreach (var claim in proof.Claims)
        {
            Require(claim is not null && missing.Remove(claim with { Evidence = "", Disposition = "" }) &&
                claim.Disposition == (claim.Kind == "publication" ? "safe-to-retry" : "retired") &&
                claim.Evidence is { Length: 64 } evidence && evidence.Any(c => c != '0') &&
                evidence.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'), "retirement evidence");
        }
        return rows;
    }

    private static RetiredCapability[] Inventory(StateSnapshot state, Guid store, Dictionary<Guid, InstanceAuthority> rows)
    {
        var claims = new List<RetiredCapability>();
        void Add(string kind, Guid id, string coordinates)
        {
            Require(id != Guid.Empty, "capability identity");
            var bytes = Encoding.UTF8.GetBytes($"{store:D}/{kind}/{id:D}/{coordinates}");
            claims.Add(new(kind, id, Convert.ToHexStringLower(SHA256.HashData(bytes)), "", ""));
        }
        foreach (var row in rows.Values.Where(r => r.Current is not null))
            Add("execution", row.Instance, JsonSerializer.Serialize(row, AuthorityType));
        foreach (var timer in state.Timers)
        {
            Require(timer.Attempt.HasValue == timer.ClaimedUntil.HasValue && timer.Attempt != Guid.Empty, "timer claim");
            if (timer.Attempt.HasValue) Add("timer", timer.Request.TimerId.Value, WorkflowRecord.Json(timer));
        }
        foreach (var row in state.Outbox)
        {
            var write = row.Write;
            var claimed = row.State == OutboxRecordState.Claimed;
            Require(Enum.IsDefined(row.State) && write.DispatchAttempt is >= 0 and < int.MaxValue &&
                write.Generation >= 0 && write.EnteredAttempt >= 0 && write.EnteredAttempt <= write.DispatchAttempt &&
                (claimed ? write.DispatchAttempt > 0 : row.ClaimedUntil is null), "outbox claim");
            // Expiry or missing ClaimedUntil does not prove a former sender stopped.
            // Generation zero has no implicit settlement guard in the direct API.
            if (write.Kind == OutboxKinds.WorkflowEvent && (claimed ||
                write.MayHaveSent && row.State is OutboxRecordState.Pending or OutboxRecordState.Retryable))
                Add("publication", write.OutboxRecordId.Value, WorkflowRecord.Json(row));
            else if (claimed) Add("outbox", write.OutboxRecordId.Value, WorkflowRecord.Json(row));
        }
        Require(claims.DistinctBy(c => (c.Kind, c.Id)).Count() == claims.Count, "duplicate capability");
        return claims.OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Id).ToArray();
    }
}
