using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using static OrcaCore.Providers.SqlServer.Internal.Conversion.CutoverCommand;
using StateSnapshot = OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine.StateSnapshot;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal enum ConversionCut { None, BeforeCreate, AfterCreate, AfterSequence, AfterCopy, AfterReplay, BeforeCommit, AfterCommit }

internal sealed partial class ConversionCoordinator(string administrator, ConversionCut interrupt = ConversionCut.None)
{
    private string ConnectionString(string database) => new SqlConnectionStringBuilder(administrator)
    {
        InitialCatalog = database, Pooling = false, Enlist = false, ApplicationName = "OrcaCore offline conversion",
        ConnectRetryCount = 0, MultipleActiveResultSets = false
    }.ConnectionString;

    private void Cut(ConversionCut boundary)
    {
        if (interrupt == boundary) throw new IOException($"Interrupted conversion at {boundary}.");
    }

    internal Task<ConversionManifest> InspectAsync(CutoverLocation location, CancellationToken token) =>
        WithSourceAsync(location, async (source, backup, proof) =>
        {
            var state = await LegacyDocuments.ReadAsync(source, long.MaxValue - 1, token).ConfigureAwait(false);
            var inventory = await LegacyAuthority.InventoryAsync(source, state, token).ConfigureAwait(false);
            // Do not infer the historic maximum from retained turns, or trust the source as its own DAG witness.
            return new ConversionManifest(1, location, proof, new(inventory), -1, DateTimeOffset.MinValue,
                new Dictionary<Guid, long>(), "", "", "");
        }, token);

    internal async Task<PublicationReceipt> ExecuteAsync(byte[] document, string expectedHash, bool status, CancellationToken token)
    {
        var digest = SHA256.HashData(document);
        Require(Digest(expectedHash) && Convert.ToHexStringLower(digest) == expectedHash, "Unreviewed conversion manifest.");
        var plan = JsonSerializer.Deserialize<ConversionManifest>(document, Strict)
            ?? throw new InvalidDataException("Missing conversion manifest.");
        Require(plan.Version == 1 && plan.WorkerHighWater is >= 0 and < long.MaxValue &&
            plan.ProviderFloor > DateTimeOffset.MinValue && plan.ProviderFloor.Offset == TimeSpan.Zero &&
            Digest(plan.WriterInventoryDigest) && Digest(plan.WorkerHighWaterDigest) && Digest(plan.DagInventoryDigest) &&
            plan.TrustedDagHeads.All(k => k.Key != Guid.Empty && k.Value > 0) &&
            plan.Retirement.Claims.All(c => c is not null), "Incomplete independent conversion proofs.");

        using var raw = JsonDocument.Parse(document, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var heads = raw.RootElement.GetProperty("trustedDagHeads").EnumerateObject().ToArray();
        Require(heads.Length == plan.TrustedDagHeads.Count &&
            heads.All(h => Guid.TryParseExact(h.Name, "D", out var id) && h.Name == id.ToString("D")),
            "Noncanonical or duplicate DAG identities.");

        return await WithSourceAsync(plan.Location, async (source, backup, proof) =>
        {
            Require(JsonSerializer.Serialize(proof, Strict) == JsonSerializer.Serialize(plan.Backup, Strict),
                "Changed source, writer, target or recovery proof.");
            var original = await LegacyDocuments.ReadAsync(source, plan.WorkerHighWater, token).ConfigureAwait(false);
            var targetSchema = new SqlServerSchema(ConnectionString(plan.Location.Target), plan.Location.Schema);
            var exists = await TargetExistsAsync(plan.Location, token).ConfigureAwait(false);
            if (!exists)
            {
                Require(!status, "No publication to verify.");
                Cut(ConversionCut.BeforeCreate);
                await targetSchema.CreateImportAsync(proof.SourceStore, digest, token).ConfigureAwait(false);
                Cut(ConversionCut.AfterCreate);
            }

            await using var connection = new SqlConnection(ConnectionString(plan.Location.Target));
            await connection.OpenAsync(token).ConfigureAwait(false);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, token)
                .ConfigureAwait(false);
            var target = new OfflineStore(connection, tx, source.Prefix);
            await SqlServerSchema.AcquireTransactionLockAsync(connection, tx, "orcacore:conversion", token).ConfigureAwait(false);
            var marker = await CheckTargetAsync(target, plan, digest, token).ConfigureAwait(false);
            if (status)
            {
                Require(marker.Receipt is not null, "Target is blocked.");
                var cold = await VerifyWitnessesAsync(source, target, original, plan, marker.Store, token).ConfigureAwait(false);
                await VerifyPublicationAsync(target, plan, marker.Store, marker.Receipt!, cold, token).ConfigureAwait(false);
                return new PublicationReceipt("verified", proof.SourceStore, marker.Store, expectedHash,
                    Convert.ToHexStringLower(marker.Receipt!));
            }
            Require(marker.Receipt is null, "Already published. Inspect the existing receipt.");
            await EmptyAsync(target, token).ConfigureAwait(false);
            await AdvanceAsync(target, plan.WorkerHighWater, token).ConfigureAwait(false);
            Cut(ConversionCut.AfterSequence);
            await LegacyDocuments.CopyAsync(source, target, token).ConfigureAwait(false);
            var rotated = await LegacyAuthority.RotateAsync(source, target, original, proof.SourceStore, marker.Store,
                plan.ProviderFloor, plan.Retirement, token).ConfigureAwait(false);
            await new SqlServerWorkflowRecords(connection, tx, target.Prefix).ImportAsync(rotated, token).ConfigureAwait(false);
            var dag = await LegacyDag.CopyAndVerifyAsync(source, target, plan.TrustedDagHeads, rotated, token).ConfigureAwait(false);
            Cut(ConversionCut.AfterCopy);
            var witnesses = await VerifyWitnessesAsync(source, target, original, plan, marker.Store, token).ConfigureAwait(false);
            Require(witnesses.Dag.SequenceEqual(dag), "DAG changed between copy and independent replay.");
            Cut(ConversionCut.AfterReplay);
            var checkedProof = await VerifyBackupAsync(source, backup, plan.Location, proof.TargetId, token).ConfigureAwait(false);
            Require(JsonSerializer.Serialize(checkedProof, Strict) == JsonSerializer.Serialize(proof, Strict),
                "Source or writer inventory changed during copy.");
            var final = await CheckTargetAsync(target, plan, digest, token).ConfigureAwait(false);
            Require(final.Store == marker.Store && final.Receipt is null, "Publication changed before switch.");
            var receipt = await ReconciliationAsync(target, plan, witnesses, token).ConfigureAwait(false);
            await PublishAsync(target, marker.Store, digest, receipt, token).ConfigureAwait(false);
            await VerifyPublicationAsync(target, plan, marker.Store, receipt, witnesses, token).ConfigureAwait(false);
            Cut(ConversionCut.BeforeCommit);
            await tx.CommitAsync(token).ConfigureAwait(false);
            Cut(ConversionCut.AfterCommit);
            return new PublicationReceipt("published", proof.SourceStore, marker.Store, expectedHash, Convert.ToHexStringLower(receipt));
        }, token).ConfigureAwait(false);
    }

    private sealed record Witnesses(byte[] Workflow, byte[] Authority, byte[] Dag);

    private static async Task<Witnesses> VerifyWitnessesAsync(OfflineStore source, OfflineStore target,
        StateSnapshot original, ConversionManifest plan, Guid store, CancellationToken token)
    {
        var expected = LegacyAuthority.Retire(original);
        var workflow = await LegacyWorkflow.ReconcileAsync(expected, target, token).ConfigureAwait(false);
        var authority = await LegacyAuthority.VerifyAsync(source, target, original, plan.Backup.SourceStore, store,
            plan.ProviderFloor, plan.Retirement, token).ConfigureAwait(false);
        var dag = await LegacyDag.VerifyAsync(source, target, plan.TrustedDagHeads, expected, token).ConfigureAwait(false);
        Require(dag.Length == 32 && workflow.Length == 32 && authority.Length == 32, "Missing reconciliation witness.");
        await LegacyDocuments.VerifyAsync(source, target, token).ConfigureAwait(false);
        return new(workflow, authority, dag);
    }

    private async Task<T> WithSourceAsync<T>(CutoverLocation location,
        Func<OfflineStore, OfflineStore, BackupProof, Task<T>> run, CancellationToken token)
    {
        var names = new[] { location.Source, location.Restored, location.Target };
        Require(names.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 &&
            names.All(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 128 && !n.Contains('\0')), "Invalid database inventory.");
        var prefix = SqlServerSchema.QuoteSchema(location.Schema) + ".";
        await using var source = new SqlConnection(ConnectionString(location.Source));
        await using var restored = new SqlConnection(ConnectionString(location.Restored));
        await source.OpenAsync(token).ConfigureAwait(false);
        await restored.OpenAsync(token).ConfigureAwait(false);
        await using var original = (SqlTransaction)await source.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        await using var backup = (SqlTransaction)await restored.BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        var left = new OfflineStore(source, original, prefix);
        var right = new OfflineStore(restored, backup, prefix);
        Guid targetId;
        await using (var target = new SqlConnection(ConnectionString(location.Target)))
        {
            await target.OpenAsync(token).ConfigureAwait(false);
            await using var tx = (SqlTransaction)await target.BeginTransactionAsync(token).ConfigureAwait(false);
            var database = await FenceAsync(new(target, tx, prefix), location.Target, false, token).ConfigureAwait(false);
            targetId = database.Id;
        }
        var proof = await VerifyBackupAsync(left, right, location, targetId, token).ConfigureAwait(false);
        return await run(left, right, proof).ConfigureAwait(false);
    }
}
