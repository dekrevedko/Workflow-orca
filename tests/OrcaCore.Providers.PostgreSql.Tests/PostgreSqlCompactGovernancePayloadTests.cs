using System.Buffers.Binary;
using Xunit;
using Compact = OrcaCore.Providers.PostgreSql.PostgreSqlCompactGovernancePayload;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed class PostgreSqlCompactGovernancePayloadTests
{
    [Fact]
    public void TwoSeparatedRunsRoundTripAgainstOneAnchor()
    {
        byte[] anchor = [.. new byte[80_000], .. "divider"u8, .. Enumerable.Repeat((byte)42, 20_000)];
        new Random(17).NextBytes(anchor.AsSpan(0, 80_000));
        byte[] payload = [1, 2, .. anchor.AsSpan(0, 80_000), 3, 4, .. anchor.AsSpan(80_007), 5];
        var stored = Assert.IsType<byte[]>(Compact.Pack(anchor, payload));
        Assert.Equal(2, stored[0]);
        Assert.True(stored.Length < 256);
        Assert.Equal(payload, Compact.Decode(256, stored, anchor));
        Assert.Throws<InvalidDataException>(() => Compact.Decode(257, stored, anchor));
        Assert.Throws<InvalidDataException>(() => Compact.Decode(256, stored, null));
    }

    [Fact]
    public void RootRequiresCompleteBoundedFrameAndCorrectPosition()
    {
        var anchor = new byte[65_536];
        var stored = Assert.IsType<byte[]>(Compact.CompressAnchor(anchor));
        Assert.Equal(anchor, Compact.Decode(257, stored, null));
        Assert.Throws<InvalidDataException>(() => Compact.Decode(258, stored, anchor));
        Assert.Throws<InvalidDataException>(() => Compact.DecodeAnchor(stored[..^1]));
        Assert.Throws<InvalidDataException>(() => Compact.DecodeAnchor([.. stored, 0]));
        Assert.Throws<InvalidDataException>(() => Compact.DecodeAnchor([3, .. stored.AsSpan(1)]));
        foreach (var size in new[] { -1, 0, 65_535, 65_537, int.MaxValue })
        {
            BinaryPrimitives.WriteInt32LittleEndian(stored.AsSpan(1), size);
            Assert.Throws<InvalidDataException>(() => Compact.DecodeAnchor(stored));
        }
    }

    [Fact]
    public void TinyAndIncompressibleAnchorsFallBackToV1()
    {
        Assert.Null(Compact.CompressAnchor(new byte[65_535]));
        var random = new byte[100_000];
        new Random(22).NextBytes(random);
        Assert.Null(Compact.CompressAnchor(random));
        Assert.Null(Compact.Pack(random, new byte[random.Length]));
    }
}
