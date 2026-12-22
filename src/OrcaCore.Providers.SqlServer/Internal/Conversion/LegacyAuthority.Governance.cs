using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.LegacyDocuments;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyAuthority
{
    // The protected closer writes one receipt fingerprint to authority and
    // the independently serialized release evidence to the governance ledger.
    private static async Task CheckGovernanceAsync(OfflineStore store,
        Dictionary<Guid, InstanceAuthority> rows, Dictionary<(Guid, string), LeaseAnchor> leases,
        StateSnapshot workflow, CancellationToken token)
    {
        var unmatched = rows.Values.SelectMany(r => r.DispositionReceipts.Keys.Select(t => (r.Instance, t))).ToHashSet();
        var partitions = new Dictionary<string, GovernanceDocument>(StringComparer.Ordinal);
        await using var command = store.Command($"""
            select payload_json from {store.Prefix}orcacore_provider_state where state_key=N'resource-governance'
            """);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is string raw)
        {
            using var document = JsonDocument.Parse(raw, Strict);
            foreach (var stream in document.RootElement.GetProperty("streams").EnumerateArray())
            {
                var partition = stream.GetProperty("partitionId").GetString()!;
                var records = stream.GetProperty("records");
                if (records.GetArrayLength() == 0) continue;
                var last = ReadRecord(records, records.GetArrayLength() - 1);
                // PR-017 also permits opaque records outside the protected lease
                // aggregate. A managed protected partition must supply its own proof.
                var managed = rows.Values.Any(r => r.Partition == partition &&
                    (r.ProtectedHead is not null || r.DispositionReceipts.Count != 0));
                var head = ParseAccounting(last);
                if (head is null)
                {
                    Require(!managed, "governance envelope");
                    continue;
                }
                partitions.Add(partition, head.State);
                CheckReceipts(last, partition, rows, unmatched);
                if (rows.Values.Any(r => r.Purged && r.Partition == partition))
                    CheckPurges(records, partition, rows, unmatched);
            }
        }
        Require(unmatched.Count == 0, "missing governance evidence");
        CheckLeases(partitions, rows, leases, workflow);
    }

    private static ReadOnlyMemory<byte> ReadRecord(JsonElement records, int index)
    {
        var record = records[index].Deserialize<ResourceGovernanceRecord>(SqlServerStateDocumentStore.JsonOptions);
        Require(record is not null && record.Sequence == index + 1, "governance proof position");
        return record.Payload;
    }

    private static void CheckReceipts(ReadOnlyMemory<byte> bytes, string partition,
        Dictionary<Guid, InstanceAuthority> rows, HashSet<(Guid, string)> unmatched, Guid? retired = null)
    {
        using var document = JsonDocument.Parse(bytes, Strict);
        var state = document.RootElement.GetProperty("State");
        foreach (var evidence in state.GetProperty("ReleaseEvidence").EnumerateArray())
        {
            if (!evidence.TryGetProperty("Disposition", out var proof) || proof.ValueKind == JsonValueKind.Null)
                continue;
            var id = evidence.GetProperty("InstanceId").GetGuid();
            if (retired.HasValue && retired != id) continue;
            var key = evidence.GetProperty("ProtectionToken").GetString();
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(evidence.GetRawText())));
            Require(!string.IsNullOrWhiteSpace(key) && unmatched.Remove((id, key)) &&
                rows[id].Partition == partition && rows[id].DispositionReceipts[key] == hash &&
                proof.GetProperty("InstanceId").GetGuid() == id && proof.GetProperty("Token").GetString() == key &&
                proof.GetProperty("Partition").GetString() == partition, "disposition receipt");
            CheckOriginalGrant(state, evidence, proof);
        }
    }

    private static void CheckPurges(JsonElement records, string partition, Dictionary<Guid, InstanceAuthority> rows,
        HashSet<(Guid, string)> unmatched)
    {
        // A historical match by itself is insufficient. Require the adjacent
        // append to be exactly the hosted purge for that one retired owner.
        for (var index = 1; index < records.GetArrayLength(); index++)
        {
            var current = ParseAccounting(ReadRecord(records, index));
            if (current?.Operation != "release-evidence-purged") continue;
            var prior = ReadRecord(records, index - 1);
            var before = ParseAccounting(prior)?.State;
            Require(before is not null, "missing pre-purge evidence");
            var after = current.State;
            var removed = before.ReleaseEvidence.Where(e => e.Disposition.HasValue &&
                !after.ReleaseEvidence.Any(r => r.ProtectionToken == e.ProtectionToken)).ToArray();
            if (removed.Length == 0) continue;
            var owner = removed[0].InstanceId;
            var id = Guid.Parse(owner);
            Require(rows.TryGetValue(id, out var row) && row.Purged && row.Partition == partition &&
                !before.Tickets.Any(t => t.InstanceId == owner) && !before.Waiters.Any(w => w.InstanceId == owner),
                "unauthorized evidence purge");
            var tokens = before.ReleaseEvidence.Where(e => e.InstanceId == owner).Select(e => e.ProtectionToken).ToHashSet();
            var expected = before with
            {
                ReleaseEvidence = before.ReleaseEvidence.Where(e => e.InstanceId != owner).ToArray(),
                ConfirmationBindings = before.ConfirmationBindings.Where(b => !tokens.Contains(b.ProtectionToken)).ToArray(),
                ReservationProvenance = before.ReservationProvenance.Where(p => p.InstanceId != owner).ToArray(),
                OwnershipConfirmations = before.OwnershipConfirmations.Where(p => p.InstanceId != owner).ToArray()
            };
            Require(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected), JsonSerializer.SerializeToElement(after)),
                "inconsistent evidence purge");
            CheckReceipts(prior, partition, rows, unmatched, id);
        }
    }

    private static void CheckOriginalGrant(JsonElement state, JsonElement evidence, JsonElement proof)
    {
        var grant = evidence.GetProperty("OriginalGrant");
        var token = proof.GetProperty("Token").GetString();
        var head = proof.GetProperty("WorkflowVersion").GetInt64();
        Require(grant.GetProperty("Store").GetGuid() != Guid.Empty &&
            grant.GetProperty("Store").GetGuid() == proof.GetProperty("OriginalStore").GetGuid() &&
            grant.GetProperty("ProtectionToken").GetString() == token &&
            grant.GetProperty("HolderKey").GetString() == evidence.GetProperty("HolderKey").GetString() &&
            grant.GetProperty("WorkflowVersion").GetInt64() > 0 && grant.GetProperty("WorkflowVersion").GetInt64() <= head &&
            grant.GetProperty("GovernanceVersion").GetInt64() > 0 && head <= proof.GetProperty("HeadVersion").GetInt64() &&
            new[] { "InstanceId", "Generation", "ObligationId", "FiberOccurrence", "ScopeOccurrence" }
                .All(name => JsonElement.DeepEquals(grant.GetProperty(name), proof.GetProperty(name))), "historical grant");
        var tickets = grant.GetProperty("Tickets").EnumerateArray().ToDictionary(t => t.GetProperty("TicketId").GetString()!);
        Require(tickets.Count > 0 && tickets.Count == grant.GetProperty("Requirements").GetArrayLength(),
            "original ticket count");
        var fields = new[] { "PoolName", "Units", "ProviderGeneration", "InstanceId", "HolderKey",
            "FiberOccurrence", "ScopeOccurrence", "ProtectionToken", "AcquiredAt" };
        foreach (var ticket in evidence.GetProperty("ReleasedTickets").EnumerateArray())
        {
            var id = ticket.GetProperty("TicketId").GetString()!;
            Require(tickets.Remove(id, out var original) &&
                fields.All(name => JsonElement.DeepEquals(ticket.GetProperty(name), original.GetProperty(name))) &&
                ticket.GetProperty("ProtectionToken").GetString() == token &&
                ticket.GetProperty("InstanceId").GetGuid() == grant.GetProperty("InstanceId").GetGuid() &&
                ticket.GetProperty("HolderKey").GetString() == grant.GetProperty("HolderKey").GetString() &&
                ticket.GetProperty("Units").GetInt32() > 0 && ticket.GetProperty("ProviderGeneration").GetInt64() > 0 &&
                grant.GetProperty("Requirements").EnumerateArray().Any(r =>
                    r.GetProperty("PoolName").GetString() == ticket.GetProperty("PoolName").GetString() &&
                    r.GetProperty("Units").GetInt32() == ticket.GetProperty("Units").GetInt32()) &&
                !state.GetProperty("Tickets").EnumerateArray().Any(t => t.GetProperty("TicketId").GetString() == id ||
                    t.GetProperty("ProtectionToken").GetString() == token), "released ticket proof");
        }
        Require(tickets.Count == 0, "incomplete ticket group");
        var intent = proof.GetProperty("Intent");
        var confirmation = evidence.GetProperty("ConfirmationId").GetString();
        Require(proof.GetProperty("Purpose").GetString() switch
        {
            "Confirm" => intent.ValueKind == JsonValueKind.Null && confirmation is not null &&
                state.GetProperty("ConfirmationBindings").EnumerateArray().Any(b =>
                    b.GetProperty("ProtectionToken").GetString() == token &&
                    b.GetProperty("ConfirmationId").GetString() == confirmation),
            "Close" => confirmation is null && intent.GetProperty("IntentId").GetGuid() != Guid.Empty &&
                intent.GetProperty("Store").GetGuid() != Guid.Empty && intent.GetProperty("Purpose").GetString() == "Close" &&
                intent.GetProperty("Generation").GetInt64() == proof.GetProperty("Generation").GetInt64() &&
                intent.GetProperty("Position").GetInt64() < head,
            _ => false
        }, "protected disposition purpose");
    }
}
