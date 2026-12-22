using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand;
using StateSnapshot = OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine.StateSnapshot;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyDocuments
{
    private sealed record Document(string Key, long Revision, int Format, string Payload, DateTimeOffset UpdatedAt);
    private static readonly JsonDocumentOptions Raw = new() { AllowDuplicateProperties = false };
    private static readonly JsonSerializerOptions Web = SqlServerStateDocumentStore.JsonOptions;

    internal static async Task<StateSnapshot> ReadAsync(OfflineStore source, long ceiling, CancellationToken token)
    {
        var documents = await ReadDocumentsAsync(source, token).ConfigureAwait(false);
        try
        {
            foreach (var row in documents)
            {
                Require(row.Revision >= 0 && row.Format == 2, "Unsupported document version.");
                switch (row.Key)
                {
                    case "resource-pools": ValidatePools(row.Payload); break;
                    case "resource-governance": ValidateGovernance(row.Payload); break;
                    case "workflow": break;
                    default: throw new InvalidDataException("Unknown predecessor document.");
                }
            }
            var workflow = documents.SingleOrDefault(d => d.Key == "workflow");
            if (workflow is not null)
            {
                var state = LegacyWorkflow.Decode(workflow.Payload, ceiling);
                await ValidateCatalogAsync(source, state, token).ConfigureAwait(false);
                return state;
            }
            await using var empty = source.Command($"""
                select case when not exists(select 1 from {source.Prefix}orcacore_instance_authority)
                    and not exists(select 1 from {source.Prefix}dag_runs)
                    and not exists(select 1 from {source.Prefix}orcacore_contract_bindings) then 1 else 0 end
                """);
            Require(documents.Count == 0 && await empty.ExecuteScalarAsync(token).ConfigureAwait(false) is 1,
                "Missing workflow document for populated store.");
            return new SqlServerWorkflowStateEngine().Capture();
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException
            or FormatException or NullReferenceException or KeyNotFoundException or OverflowException or NotSupportedException)
        {
            throw new InvalidDataException("Damaged source documents.", error);
        }
    }

    private static async Task<List<Document>> ReadDocumentsAsync(OfflineStore store, CancellationToken token)
    {
        await using var command = store.Command($"""
            select state_key,state_revision,payload_format,payload_json,updated_at
            from {store.Prefix}orcacore_provider_state order by state_key collate Latin1_General_100_BIN2
            """);
        var rows = new List<Document>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            rows.Add(new(reader.GetString(0), reader.GetInt64(1), reader.GetInt32(2),
                reader.GetString(3), reader.GetDateTimeOffset(4)));
        return rows;
    }

    private static async Task ValidateCatalogAsync(OfflineStore source, StateSnapshot state, CancellationToken token)
    {
        var definitions = new Dictionary<string, (string Plan, string Digest)>(StringComparer.Ordinal);
        await using var command = source.Command($"select key_digest,key_bytes,canonical from {source.Prefix}orcacore_contract_bindings");
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var key = (byte[])reader.GetValue(1);
            Require(key.Length > 0 && key.Length % 2 == 0 && SHA256.HashData(key).SequenceEqual((byte[])reader.GetValue(0)),
                "Invalid catalog key binding.");
            // Catalog keys use UTF-16 code units, including ordinal forms with embedded zeros.
            var name = string.Create(key.Length / 2, key, static (span, bytes) =>
            {
                for (var i = 0; i < span.Length; i++) span[i] = (char)(bytes[2 * i] | (bytes[2 * i + 1] << 8));
            });
            var canonical = reader.GetString(2);
            new WorkflowCatalogEntry(name, canonical).Validate();
            if (!name.StartsWith("definition/", StringComparison.Ordinal)) continue;
            using var binding = JsonDocument.Parse(canonical, Raw);
            var document = binding.RootElement;
            var plan = document.GetProperty("plan").GetString();
            var digest = document.GetProperty("digest").GetString();
            var manifest = Encoding.UTF8.GetBytes(document.GetProperty("manifest").GetRawText());
            Require(!string.IsNullOrWhiteSpace(plan) && digest == Convert.ToHexStringLower(SHA256.HashData(manifest)),
                "Canonical workflow definition changed.");
            definitions.Add(name, (plan!, digest!));
        }
        foreach (var start in state.StartIdempotency.Where(row => row.ContractDigest is not null))
        {
            var key = FormattableString.Invariant($"definition/{start.DefinitionId.Value:N}/{start.DefinitionVersion.Value}");
            Require(definitions.TryGetValue(key, out var binding) &&
                binding.Plan == start.DefinitionFingerprint && binding.Digest == start.ContractDigest,
                "Missing or mismatched workflow definition.");
        }
    }

    private static void ValidateGovernance(string payload)
    {
        using var raw = JsonDocument.Parse(payload, Raw);
        var streams = raw.RootElement.GetProperty("streams").EnumerateArray().ToArray();
        var typed = raw.RootElement.Deserialize<SqlServerResourceGovernanceStateEngine.StateSnapshot>(Web)!;
        var canonical = JsonSerializer.SerializeToNode(typed, Web)!;
        foreach (var (stream, index) in streams.Select((value, i) => (value, i)))
        {
            Require(!string.IsNullOrWhiteSpace(stream.GetProperty("partitionId").GetString()), "Invalid partition.");
            // The sole PR-017 exception is a missing version. Its value is the length of the committed log.
            if (!stream.TryGetProperty("version", out _)) canonical["streams"]![index]!.AsObject().Remove("version");
        }
        Require(JsonElement.DeepEquals(raw.RootElement, JsonSerializer.SerializeToElement(canonical)),
            "Unexpected governance fields.");
        _ = new SqlServerResourceGovernanceStateEngine(typed); // verifies version, order and every checksum
        foreach (var stream in typed.Streams)
        {
            bool? hosted = null;
            foreach (var record in stream.Records)
            {
                var envelope = ParseAccounting(record.Payload);
                hosted ??= envelope is not null;
                Require(hosted == (envelope is not null), "Mixed opaque and hosted governance records.");
                if (envelope is not null) ValidateAccounting(envelope.State, record.Sequence);
            }
        }
    }

    private static void ValidatePools(string payload)
    {
        using var raw = JsonDocument.Parse(payload, Raw);
        var typed = raw.RootElement.Deserialize<SqlServerResourcePoolStateEngine.StateSnapshot>(Web)!;
        Require(JsonElement.DeepEquals(raw.RootElement, JsonSerializer.SerializeToElement(typed, Web)),
            "Unexpected pool fields.");
        var definitions = typed.Pools.ToDictionary(p => p.Name, p => p.State, StringComparer.Ordinal);
        var identities = new HashSet<Guid>();
        var generations = new HashSet<(string, long)>();
        foreach (var (name, state) in definitions)
        {
            ResourcePoolDecisions.ValidatePool(state.CreationDefinition);
            var held = typed.Tickets.Where(t => t.PoolName == name).Sum(t => (long)t.Count);
            Require(name == state.CreationDefinition.Name && state.NextProviderGeneration >= 0 &&
                state.CurrentCapacity >= held, "Invalid pool capacity or generation.");
        }
        void ValidateReservation(ResourcePoolTicket ticket)
        {
            Require(ticket.TicketId != Guid.Empty && identities.Add(ticket.TicketId) &&
                    ticket.HolderInstanceId.Value != Guid.Empty && !string.IsNullOrWhiteSpace(ticket.HolderKey) &&
                    ticket.Count > 0 && definitions.TryGetValue(ticket.PoolName, out var state) &&
                    ticket.ProviderGeneration > 0 && ticket.ProviderGeneration <= state.NextProviderGeneration &&
                    generations.Add((ticket.PoolName, ticket.ProviderGeneration)), "Invalid reservation evidence.");
        }

        // Expiry saves the ticket just before marking it. A release moves the marked copy
        // into evidence, and purging evidence intentionally leaves the expiry history intact.
        var expired = typed.ExpiredTickets.ToDictionary(e => e.Ticket.TicketId);
        foreach (var entry in expired.Values)
            Require(!entry.Ticket.ReviewMarked && entry.Ticket.ReviewDeadline <= entry.ExpiredAt,
                "Invalid pool expiry.");
        foreach (var ticket in typed.Tickets.Concat(typed.ReleaseEvidence.SelectMany(e => e.ReleasedTickets)))
        {
            ValidateReservation(ticket);
            Require(expired.Remove(ticket.TicketId, out var entry) == ticket.ReviewMarked &&
                (entry is null || WorkflowRecord.Json(entry.Ticket with { ReviewMarked = true }) == WorkflowRecord.Json(ticket)),
                "Pool expiry disagrees with its reservation.");
        }
        foreach (var entry in expired.Values) ValidateReservation(entry.Ticket);
        var waiters = new HashSet<(Guid, string)>();
        foreach (var waiter in typed.Waiters)
            Require(waiter.WaiterId != Guid.Empty && identities.Add(waiter.WaiterId) &&
                waiters.Add((waiter.HolderInstanceId.Value, waiter.HolderKey)) &&
                !string.IsNullOrWhiteSpace(waiter.HolderKey) && waiter.Requirements.Count > 0 &&
                waiter.Requirements.All(r => definitions.ContainsKey(r.PoolName) && r.Count > 0), "Invalid pool waiter.");
        var confirmations = typed.ConfirmationBindings.ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal);
        var tokens = typed.ProtectionTokens.ToDictionary(b => b.Key, b => b.Value, StringComparer.Ordinal);
        foreach (var record in typed.ReleaseEvidence)
        {
            Require(record.ReleasedTickets.Count > 0 && record.ReleasedTickets.All(t =>
                t.HolderInstanceId.Equals(record.HolderInstanceId) && t.HolderKey == record.HolderKey), "Unbound released tickets.");
            if (record.ProtectionToken is { } protection)
                Require(protection.Equals(tokens[ResourcePoolDecisions.HolderIdentity(record.HolderInstanceId, record.HolderKey)]),
                    "Wrong holder release token.");
            if (record.ConfirmationId is { } confirmation)
                Require(confirmations.Remove(confirmation.Value, out var value) && value == record.ProtectionToken?.Value,
                    "Unbound confirmation evidence.");
        }
        Require(confirmations.Count == 0 && typed.AuditRecords.All(r => r.AuditId != Guid.Empty && identities.Add(r.AuditId)),
            "Missing release evidence or duplicate pool audit.");
    }

    internal static async Task CopyAsync(OfflineStore source, OfflineStore target, CancellationToken token)
    {
        var prefix = SqlServerSchema.QuoteSchema(source.Connection.Database) + "." + source.Prefix;
        await using var copy = target.Command($"""
            insert {target.Prefix}orcacore_provider_state(state_key,state_revision,payload_format,payload_json,updated_at)
            select state_key,state_revision,payload_format,payload_json,updated_at
            from {prefix}orcacore_provider_state where state_key<>N'workflow';
            insert {target.Prefix}orcacore_contract_bindings(key_digest,key_bytes,canonical)
            select key_digest,key_bytes,canonical from {prefix}orcacore_contract_bindings;
            """);
        await copy.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal static async Task VerifyAsync(OfflineStore source, OfflineStore target, CancellationToken token)
    {
        var expected = await ReadDocumentsAsync(source, token).ConfigureAwait(false);
        var actual = await ReadDocumentsAsync(target, token).ConfigureAwait(false);
        var retained = expected.Where(d => d.Key != "workflow").ToList();
        Require(retained.SequenceEqual(actual) && retained.Zip(actual).All(p => p.First.UpdatedAt.EqualsExact(p.Second.UpdatedAt)),
            "Resource document evidence changed.");
        var bindings = await source.HashAsync("orcacore_contract_bindings", "key_digest", token).ConfigureAwait(false);
        var copied = await target.HashAsync("orcacore_contract_bindings", "key_digest", token).ConfigureAwait(false);
        Require(bindings.SequenceEqual(copied), "Contract catalog differs.");
    }
}
