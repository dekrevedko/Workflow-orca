using System.Buffers.Binary;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Providers.PostgreSql;

/// <summary>
/// RC1 storage format and common byte-range primitives. All physical formats
/// preserve the original v1 record bytes and checksum.
/// </summary>
internal static class PostgreSqlGovernancePayload
{
    // Group size is part of the physical format. Changing it needs a new decoder.
    internal const int GroupSize = 64;
    internal const string Shared = "orcacore-resource-governance-v1/pg-shared-64-v1";
    private const int HeaderSize = 12;
    private const int ProbeSize = 256;
    private const int MinimumMatch = 4096;

    internal static long Anchor(long sequence) => sequence - (sequence - 1) % GroupSize;

    internal static byte[]? Pack(ReadOnlySpan<byte> anchor, ReadOnlySpan<byte> payload)
    {
        if (anchor.Length < MinimumMatch || payload.Length < MinimumMatch) return null;

        // A long middle run survives changes to both ends. A missed match costs
        // space only. Prefer an aligned match for repetitive binary payloads.
        var source = anchor.Length / 2;
        var probe = anchor.Slice(source, ProbeSize);
        var target = payload.Length >= source + ProbeSize && payload.Slice(source, ProbeSize).SequenceEqual(probe)
            ? source : payload.IndexOf(probe);
        if (target < 0) return null;
        var end = target + payload[target..].CommonPrefixLength(anchor[source..]);
        while (source >= ProbeSize && target >= ProbeSize &&
               anchor.Slice(source - ProbeSize, ProbeSize).SequenceEqual(payload.Slice(target - ProbeSize, ProbeSize)))
        {
            source -= ProbeSize;
            target -= ProbeSize;
        }
        while (source > 0 && target > 0 && anchor[source - 1] == payload[target - 1])
        {
            source--;
            target--;
        }

        var shared = end - target;
        if (shared < MinimumMatch) return null;
        var packed = new byte[payload.Length - shared + HeaderSize];
        BinaryPrimitives.WriteInt32LittleEndian(packed, target);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(4), source);
        BinaryPrimitives.WriteInt32LittleEndian(packed.AsSpan(8), shared);
        payload[..target].CopyTo(packed.AsSpan(HeaderSize));
        payload[end..].CopyTo(packed.AsSpan(HeaderSize + target));
        return packed;
    }

    internal static ResourceGovernanceRecord Decode(long sequence, string format, byte[] stored,
        string checksum, byte[]? anchor)
    {
        if (format != Shared)
            return ResourceGovernanceRecord.FromPersisted(sequence, format, stored, checksum);
        if (anchor is null || Anchor(sequence) == sequence)
            throw new InvalidDataException("Missing governance anchor or invalid shared record.");
        return ResourceGovernanceRecord.FromPersisted(sequence, ResourceGovernanceRecord.V1Format,
            Expand(stored, anchor), checksum);
    }

    internal static byte[] Expand(byte[] stored, byte[] anchor)
    {
        if (stored.Length < HeaderSize)
            throw new InvalidDataException("Missing governance anchor or invalid shared record.");

        var prefix = BinaryPrimitives.ReadInt32LittleEndian(stored);
        var offset = BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(4));
        var count = BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(8));
        var literal = stored.AsSpan(HeaderSize);
        if ((uint)prefix > (uint)literal.Length || (uint)offset > (uint)anchor.Length ||
            count < MinimumMatch || count > anchor.Length - offset || count > Array.MaxLength - literal.Length)
            throw new InvalidDataException("Invalid governance shared byte range.");

        var payload = new byte[literal.Length + count];
        literal[..prefix].CopyTo(payload);
        anchor.AsSpan(offset, count).CopyTo(payload.AsSpan(prefix));
        literal[prefix..].CopyTo(payload.AsSpan(prefix + count));
        return payload;
    }
}
