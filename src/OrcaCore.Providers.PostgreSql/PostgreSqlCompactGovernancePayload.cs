using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace OrcaCore.Providers.PostgreSql;

/// <summary>
/// A large group has one independent compressed anchor. Other rows can reuse
/// up to two runs from it (e.g. two growing arrays separated by live data).
/// Both runs refer directly to the anchor. Decoding never follows a chain.
/// </summary>
internal static class PostgreSqlCompactGovernancePayload
{
    internal const int GroupSize = 256;
    internal const string Format = "orcacore-resource-governance-v1/pg-brotli-256-v2";
    private const int MinimumAnchor = 64 * 1024;
    // Bound decompression even when a header has been damaged. Larger inputs
    // remain legal v1 records and fall back to the original storage path.
    private const int MaximumFrame = 64 * 1024 * 1024;
    private const int HeaderSize = 5;

    internal static long Anchor(long sequence) => sequence - (sequence - 1) % GroupSize;

    internal static byte[]? CompressAnchor(ReadOnlySpan<byte> payload) =>
        payload.Length is >= MinimumAnchor and <= MaximumFrame ? Compress(payload, 0) : null;

    internal static byte[]? Pack(byte[] anchor, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaximumFrame) return null;
        var first = PostgreSqlGovernancePayload.Pack(anchor, payload);
        if (first is null) return null;

        // Search the unused suffix for an independent second match. Store its
        // absolute offset so Expand can use the same unmodified anchor twice.
        var start = BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(4)) +
                    BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(8));
        var second = PostgreSqlGovernancePayload.Pack(anchor.AsSpan(start), first);
        if (second is not null)
        {
            var offset = BinaryPrimitives.ReadInt32LittleEndian(second.AsSpan(4));
            BinaryPrimitives.WriteInt32LittleEndian(second.AsSpan(4), start + offset);
        }
        return Compress(second ?? first, second is null ? (byte)1 : (byte)2);
    }

    private static byte[]? Compress(ReadOnlySpan<byte> bytes, byte ranges)
    {
        // Format: range count, little-endian uncompressed frame length, Brotli stream.
        // Use a low quality setting on the write path, inside the partition lock.
        var capacity = ranges == 0 ? bytes.Length - HeaderSize : BrotliEncoder.GetMaxCompressedLength(bytes.Length);
        var buffer = ArrayPool<byte>.Shared.Rent(capacity + HeaderSize);
        try
        {
            buffer[0] = ranges;
            BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(1), bytes.Length);
            if (!BrotliEncoder.TryCompress(bytes, buffer.AsSpan(HeaderSize, capacity),
                    out var written, quality: 2, window: 22))
                return null;
            return buffer.AsSpan(0, HeaderSize + written).ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal static byte[] DecodeAnchor(byte[] stored) => DecodeFrame(stored, null, true);

    internal static byte[] Decode(long sequence, byte[] stored, byte[]? anchor) =>
        DecodeFrame(stored, anchor, sequence == Anchor(sequence));

    private static byte[] DecodeFrame(byte[] stored, byte[]? anchor, bool root)
    {
        if (stored.Length <= HeaderSize) throw new InvalidDataException("Truncated governance frame.");
        var ranges = stored[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(stored.AsSpan(1));
        if (length is <= 0 or > MaximumFrame || ranges > 2 || root != (ranges == 0) ||
            (root && length < MinimumAnchor) || (!root && anchor is null))
            throw new InvalidDataException("Invalid governance frame or missing anchor.");

        using var decoder = new BrotliDecoder();
        var bytes = new byte[length];
        if (decoder.Decompress(stored.AsSpan(HeaderSize), bytes, out var consumed, out var written) != OperationStatus.Done ||
            written != length || consumed != stored.Length - HeaderSize)
            throw new InvalidDataException("Invalid compressed governance data.");

        for (var i = 0; i < ranges; i++)
            bytes = PostgreSqlGovernancePayload.Expand(bytes, anchor!);
        return bytes;
    }
}
