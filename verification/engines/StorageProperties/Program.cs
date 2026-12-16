using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using FsCheck.Fluent;
using Npgsql;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.Verification;
using Testcontainers.PostgreSql;
using Codec = OrcaCore.Providers.PostgreSql.PostgreSqlGovernancePayload;

if (args is ["--postgres"])
{
    await DatabaseAsync();
    return 0;
}
using var lean = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]), "--runtime")
{
    RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
})!;
try
{
    var cases = Arb.From(
        from seed in Gen.Choose(1, 1000000)
        from length in Gen.Elements(0, 255, 4095, 4096, 4097, 8192, 16384)
        from sequence in Gen.Elements(2, 63, 64, 65, 66, 127, 128, 129, 130)
        from mode in Gen.Choose(0, 3)
        select new Sample(seed, length, sequence, mode),
        x => x.Seed == 0 ? [] : new[] { x with { Seed = 0 } });
    // Deterministic wire fixture independent of the current encoder.
    if (Codec.Shared != "orcacore-resource-governance-v1/pg-shared-64-v1") throw new InvalidDataException();
    byte[] zeros = new byte[4096];
    byte[] header = [0,0,0,0, 0,0,0,0, 0,16,0,0];
    if (!Codec.Decode(2, Codec.Shared, header, Hash(zeros), zeros).Payload.Span.SequenceEqual(zeros))
        throw new InvalidDataException("Historical shared format");
    Reject(() => Codec.Decode(2, Codec.Shared, header, Hash(zeros), null));
    Reject(() => Codec.Decode(1, Codec.Shared, header, Hash(zeros), zeros));
    Reject(() => Codec.Decode(2, "unknown", header, Hash(zeros), zeros));
    Reject(() => Codec.Decode(2, Codec.Shared, header[..11], Hash(zeros), zeros));
    foreach (int field in new[] { 0, 4, 8 })
    foreach (int invalid in new[] { -1, int.MaxValue })
    {
        var broken = header.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(broken.AsSpan(field), invalid);
        Reject(() => Codec.Decode(2, Codec.Shared, broken, Hash(zeros), zeros));
    }
    if (await CompareAsync(new Sample(99, 8192, 66, 4), false) is { } error)
        throw new InvalidDataException(error);
    return TraceRunner.Run(args[1..], "shared storage", cases, CompareAsync,
        "Control shifts the group anchor");
}
finally
{
    lean.StandardInput.Close();
    await lean.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
    if (lean.ExitCode != 0) throw new InvalidDataException("Lean failed");
}

async Task<string?> CompareAsync(Sample x, bool control)
{
    var rng = new Random(x.Seed);
    var anchor = new byte[x.Length];
    if (x.Mode != 0) rng.NextBytes(anchor);
    var payload = anchor.ToArray();
    if (x.Mode == 1) rng.NextBytes(payload);
    if (x.Mode == 2) payload = [.. new byte[rng.Next(1, 100)], .. anchor, 42];
    if (x.Mode == 4)
        payload = [(byte)(anchor[999] ^ 1), .. anchor[1000..7000], (byte)(anchor[7000] ^ 1)];
    var expected = 1 + 64 * ((x.Sequence - 1) / 64);
    if (Codec.Anchor(x.Sequence) + (control ? 1 : 0) != expected) return "wrong group anchor";
    var packed = Codec.Pack(anchor, payload);
    if (x.Length >= 4096 && x.Mode != 1 && packed is null) return "missed shared range";
    if (x.Length < 4096 && packed != null) return "undersized shared range";
    if (packed == null || x.Sequence == expected)
    {
        var full = Codec.Decode(x.Sequence, ResourceGovernanceRecord.V1Format, payload, Hash(payload), null);
        return full.Payload.Span.SequenceEqual(payload) ? null : "literal mismatch";
    }
    var decoded = Codec.Decode(x.Sequence, Codec.Shared, packed, Hash(payload), anchor);
    if (!decoded.Payload.Span.SequenceEqual(payload)) return "codec mismatch";
    Reject(() => Codec.Decode(x.Sequence, Codec.Shared, packed, Hash([1]), anchor));
    var damaged = anchor.ToArray();
    int Field(int i) => BinaryPrimitives.ReadInt32LittleEndian(packed.AsSpan(i));
    if (x.Mode == 4 && (Field(0) != 1 || Field(4) != 1000 || Field(8) != 6000 || packed.Length != 14))
        return "wrong middle splice";
    damaged[Field(4)] ^= 1;
    Reject(() => Codec.Decode(x.Sequence, Codec.Shared, packed, Hash(payload), damaged));
    int[] input = [21, x.Sequence, Field(0), Field(4), Field(8), anchor.Length,
        .. anchor.Select(b => (int)b), .. packed.Skip(12).Select(b => (int)b)];
    await lean.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input));
    var result = JsonSerializer.Deserialize<int[]>((await lean.StandardOutput.ReadLineAsync()
        .WaitAsync(TimeSpan.FromSeconds(20)))!)!;
    return result[0] == expected && result.Skip(1).SequenceEqual(payload.Select(b => (int)b))
        ? null : "Lean reconstruction mismatch";
}

static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

static void Reject(Action read)
{
    try { read(); }
    catch (Exception ex) when (ex is InvalidDataException or ArgumentException or NotSupportedException) { return; }
    throw new InvalidDataException("Accepted corrupt record");
}

static async Task DatabaseAsync()
{
    await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
    using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
    var ct = limit.Token;
    await db.StartAsync(ct);
    await PostgresPages.CompareAsync(db.GetConnectionString(), ct);
    var rng = new Random(1701);
    foreach (int seed in new[] { 19, 97, 153 })
    {
        var partition = ResourceGovernancePartitionId.Create($"history-{seed}");
        var expected = new List<ResourceGovernanceRecord>();
        byte[] common = new byte[5000 + seed];
        rng.NextBytes(common);
        while (expected.Count < 135)
        {
            var batch = Enumerable.Range(expected.Count + 1, Math.Min(135 - expected.Count, rng.Next(1, 40)))
                .Select(i =>
                {
                    byte[] bytes = i % 11 == 0 ? [1,2,3] : [(byte)i, .. common, (byte)(i + 1)];
                    return ResourceGovernanceRecord.FromPersisted(i, ResourceGovernanceRecord.V1Format, bytes, Hash(bytes));
                }).ToArray();
            await using (var writer = NpgsqlDataSource.Create(db.GetConnectionString()))
                await new PostgreSqlResourceGovernanceStore(writer).AppendAsync(partition, expected.Count, batch, ct);
            expected.AddRange(batch);
            await using var reader = NpgsqlDataSource.Create(db.GetConnectionString());
            var store = new PostgreSqlResourceGovernanceStore(reader);
            var latest = (await store.LoadLatestAsync(partition, ct)).Record!;
            var audit = (await store.LoadAsync(partition, ct)).Records;
            if (latest.FormatId != ResourceGovernanceRecord.V1Format || latest.Checksum != expected[^1].Checksum ||
                latest.Sequence != expected.Count || !latest.Payload.Span.SequenceEqual(expected[^1].Payload.Span) ||
                audit.Count != expected.Count || audit.Where((r,i) => r.Sequence != i + 1 ||
                    r.FormatId != ResourceGovernanceRecord.V1Format || r.Checksum != expected[i].Checksum ||
                    !r.Payload.Span.SequenceEqual(expected[i].Payload.Span)).Any())
                throw new InvalidDataException("Head or history diverged after reconnect");
        }
        await using var inspect = NpgsqlDataSource.Create(db.GetConnectionString());
        await using var query = inspect.CreateCommand("""
            select sequence, format_id, payload, checksum from orcacore_resource_governance_records
            where partition_id = $1 order by sequence
            """);
        query.Parameters.Add(new NpgsqlParameter<string> { TypedValue = partition.Value });
        await using var rows = await query.ExecuteReaderAsync(ct);
        int count = 0;
        while (await rows.ReadAsync(ct))
        {
            int i = ++count;
            var bytes = rows.GetFieldValue<byte[]>(2);
            bool full = (i - 1) % 64 == 0 || i % 11 == 0;
            if (rows.GetString(3) != expected[i - 1].Checksum || rows.GetInt64(0) != i || rows.GetString(1) != (full ? ResourceGovernanceRecord.V1Format : Codec.Shared) ||
                (full ? !bytes.AsSpan().SequenceEqual(expected[i - 1].Payload.Span) : bytes.Length >= common.Length))
                throw new InvalidDataException($"Unexpected physical row {i}");
        }
        if (count != expected.Count) throw new InvalidDataException("Missing rows");
    }
    Console.WriteLine("405 records across three PostgreSQL histories matched after every batch");
}

internal sealed record Sample(int Seed, int Length, int Sequence, int Mode);
