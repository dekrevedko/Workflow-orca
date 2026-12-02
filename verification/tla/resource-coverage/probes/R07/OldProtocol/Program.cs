using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;

if (args.Length != 3 || !Guid.TryParseExact(args[2], "N", out var nonce))
    throw new ArgumentException("Expected input, output and controller nonce.");
var assembly = typeof(DurableOwnedObligationState).Assembly;
if (typeof(DurableOwnedObligationState).GetProperty("LeaseQuarantinedAt") is not null)
    throw new InvalidOperationException("Expected actual pre-member protocol binary.");
var source = File.ReadAllBytes(args[0]);
var envelope = DurableExecutionEnvelopeV2.Deserialize(source);
var leases = envelope.OwnedObligations.Where(row => row.ProtectionToken is not null).ToArray();
if (leases.Length == 0 || leases.All(row => row.LeasePhase != "Quarantined"))
    throw new InvalidOperationException("Real Q occurrence required.");
var rewritten = envelope.Serialize();
File.WriteAllBytes(args[1], rewritten);
Console.WriteLine(JsonSerializer.Serialize(new
{
    path = assembly.Location, sha256 = Digest(assembly.Location), mvid = assembly.ManifestModule.ModuleVersionId,
    worker = Identity(Assembly.GetExecutingAssembly()), workerPid = Environment.ProcessId, nonce = nonce.ToString("N"),
    memberAbsent = true, inputSha256 = Convert.ToHexStringLower(SHA256.HashData(source)),
    outputSha256 = Convert.ToHexStringLower(SHA256.HashData(rewritten)), envelope.EnvelopeVersion, envelope.InstanceId,
    leases = leases.Select(row => new { row.ObligationId, row.ProtectionToken, row.LeasePhase, row.LeaseTickets })
}));

static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
static object Identity(Assembly value) => new { path = value.Location, sha256 = Digest(value.Location), mvid = value.ManifestModule.ModuleVersionId };
