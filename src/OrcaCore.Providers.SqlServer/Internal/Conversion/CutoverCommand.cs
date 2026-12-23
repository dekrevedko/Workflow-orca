using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal sealed record CutoverLocation(string Source, string Restored, string Target, string Schema);
internal sealed record BackupProof(Guid BackupSet, Guid Family, decimal LastLsn, Guid SourceId, Guid RestoredId,
    Guid TargetId, Guid SourceStore, string SourceDigest, string[] DisabledLogins);
internal sealed record ConversionManifest(int Version, CutoverLocation Location, BackupProof Backup,
    RetirementProof Retirement, long WorkerHighWater, DateTimeOffset ProviderFloor,
    IReadOnlyDictionary<Guid, long> TrustedDagHeads, string WriterInventoryDigest,
    string WorkerHighWaterDigest, string DagInventoryDigest);

internal sealed record PublicationReceipt(string Status, Guid Source, Guid Target, string Manifest, string Reconciliation);

internal static class CutoverCommand
{
    internal static readonly JsonSerializerOptions Strict = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not (["inspect", _, _, _, _] or ["apply" or "status", _, _]))
        {
            Console.Error.WriteLine("Set ORCACORE_CUTOVER_CONNECTION_STRING and use --cutover inspect <source-db> " +
                "<restored-db> <target-db> <schema> or --cutover apply|status <reviewed-manifest.json> <sha256>.");
            return 64;
        }
        try
        {
            var connection = Environment.GetEnvironmentVariable("ORCACORE_CUTOVER_CONNECTION_STRING");
            ArgumentException.ThrowIfNullOrWhiteSpace(connection);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            var operation = new ConversionCoordinator(connection);
            if (args[0] == "inspect")
            {
                var draft = await operation.InspectAsync(new(args[1], args[2], args[3], args[4]), deadline.Token)
                    .ConfigureAwait(false);
                Console.WriteLine(JsonSerializer.Serialize(draft, Strict));
            }
            else
            {
                var manifest = await File.ReadAllBytesAsync(args[1], deadline.Token).ConfigureAwait(false);
                var receipt = await operation.ExecuteAsync(manifest, args[2], args[0] == "status", deadline.Token)
                    .ConfigureAwait(false);
                Console.WriteLine(JsonSerializer.Serialize(receipt, Strict));
            }
            return 0;
        }
        catch (Exception error) when (error is SqlException or InvalidOperationException or InvalidDataException
            or ArgumentException or JsonException or FormatException or IOException or OperationCanceledException
            or UnauthorizedAccessException or TimeoutException or OverflowException or CryptographicException
            or NotSupportedException or InvalidCastException or KeyNotFoundException)
        {
            // Native errors can include connection details or raw application payloads.
            Console.Error.WriteLine("Cutover unverified. Keep all endpoints isolated. Resolve any uncertain switch " +
                "using status with the exact reviewed manifest. Do not resume predecessor writes.");
            return 2;
        }
    }

    internal static bool Digest(string text) =>
        text.Length == 64 && text.Any(c => c != '0') && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }
}
