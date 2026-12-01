using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using OrcaCore.Abstractions.Durable;

if (args.Length > 1 && args[0] == "--inspect")
{
    Console.WriteLine(JsonSerializer.Serialize(args.Skip(1).Select(path =>
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return new { path = Path.GetFullPath(path), sha256 = Digest(path), mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid) };
    }).ToArray()));
    return;
}

if (args.Length != 5 || !Guid.TryParseExact(args[2], "N", out var nonce))
    throw new ArgumentException("Expected input, expected timestamp or null, controller nonce, roundtrip output and precise output.");
var input = File.ReadAllBytes(args[0]);
var envelope = DurableExecutionEnvelopeV2.Deserialize(input);
var lease = envelope.OwnedObligations.Single(row => row.LeasePhase == "Quarantined");
var expected = args[1] == "null" ? (DateTimeOffset?)null : DateTimeOffset.Parse(args[1], CultureInfo.InvariantCulture);
if (lease.LeaseQuarantinedAt != expected)
    throw new InvalidOperationException("Current reader time differs from independently expected value.");
var output = envelope.Serialize();
File.WriteAllBytes(args[3], output);
var restored = DurableExecutionEnvelopeV2.Deserialize(output);
if (restored.OwnedObligations.Single(row => row.ProtectionToken == lease.ProtectionToken).LeaseQuarantinedAt != expected)
    throw new InvalidOperationException("Current roundtrip lost time.");
var field = JsonNode.Parse(output)!["ownedObligations"]!.AsArray()
    .Single(row => row!["protectionToken"]!.GetValue<string>() == lease.ProtectionToken)!.AsObject();
if (expected is null && field.ContainsKey("leaseQuarantinedAt"))
    throw new InvalidOperationException("Unknown time must be absent on write.");
var precise = DateTimeOffset.Parse("2031-02-03T04:05:06.1234567+05:30", CultureInfo.InvariantCulture);
var changed = envelope with { OwnedObligations = envelope.OwnedObligations.Select(row =>
    row == lease ? row with { LeaseQuarantinedAt = precise } : row).ToArray() };
var preciseOutput = changed.Serialize();
File.WriteAllBytes(args[4], preciseOutput);
var exact = DurableExecutionEnvelopeV2.Deserialize(preciseOutput).OwnedObligations
    .Single(row => row.ProtectionToken == lease.ProtectionToken).LeaseQuarantinedAt
    ?? throw new InvalidOperationException("Missing roundtrip timestamp.");
if (exact != precise || exact.Ticks != precise.Ticks || exact.Offset != precise.Offset)
    throw new InvalidOperationException("Ticks/offset not retained.");
var assembly = typeof(DurableOwnedObligationState).Assembly;
Console.WriteLine(JsonSerializer.Serialize(new
{
    path = assembly.Location, sha256 = Digest(assembly.Location), mvid = assembly.ManifestModule.ModuleVersionId,
    worker = Identity(Assembly.GetExecutingAssembly()), workerPid = Environment.ProcessId, nonce = nonce.ToString("N"),
    memberPresent = typeof(DurableOwnedObligationState).GetProperty("LeaseQuarantinedAt") is not null,
    inputSha256 = Convert.ToHexStringLower(SHA256.HashData(input)), outputSha256 = Convert.ToHexStringLower(SHA256.HashData(output)),
    preciseOutputSha256 = Convert.ToHexStringLower(SHA256.HashData(preciseOutput)),
    expected, preciseTicks = precise.Ticks, roundtripTicks = exact.Ticks, preciseOffsetTicks = precise.Offset.Ticks,
    roundtripOffsetTicks = exact.Offset.Ticks, lease.ProtectionToken, lease.LeasePhase, ticketCount = lease.LeaseTickets.Count
}));

static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
static object Identity(Assembly value) => new { path = value.Location, sha256 = Digest(value.Location), mvid = value.ManifestModule.ModuleVersionId };
