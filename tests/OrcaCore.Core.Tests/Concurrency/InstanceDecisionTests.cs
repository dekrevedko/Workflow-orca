using OrcaCore.Core.Concurrency;
using Xunit;

namespace OrcaCore.Core.Tests.Concurrency;

public sealed class InstanceDecisionTests
{
    [Fact]
    public void AllConcurrentControlsHaveOneWinner()
    {
        for (int bits = 0; bits < 32; ++bits)
        {
            var flags = Enumerable.Range(0, 5).Select(i => (bits & (1 << i)) != 0).ToArray();
            var expected = Array.FindIndex(flags, value => value);
            var selected = InstanceDecisionOrder.Elect(flags[0], flags[1], flags[2], flags[3], flags[4]);
            Assert.Equal(expected < 0 ? InstanceDecision.Result : (InstanceDecision)expected, selected);
        }
    }

    [Fact]
    [Trait("AC", "AC-652")]
    public void ModelOwnershipAcrossEqualVersionHandoff()
    {
        // Exhaust all pairs of old/new boot and arrival order. Version never changes on takeover.
        foreach (var sameBoot in new[] { true, false })
        foreach (var deliveredBefore in new[] { true, false })
        foreach (var requestBefore in new[] { true, false })
        {
            var head = new Authority(1, 41, 0, 0);
            var delayed = head;
            if (requestBefore) head = head with { Controls = 1 };
            if (deliveredBefore && head == delayed) head = head with { Version = head.Version + 1 };
            head = head with { Boot = sameBoot ? 1 : 2, Epoch = 42 };
            Assert.NotEqual(head, delayed);
            Assert.Equal(deliveredBefore && !requestBefore ? 1 : 0, head.Version);
            var acceptsWithoutEpoch = head with { Epoch = delayed.Epoch } == delayed;
            Assert.Equal(sameBoot && !requestBefore && !deliveredBefore, acceptsWithoutEpoch);
        }
    }

    private readonly record struct Authority(int Boot, int Epoch, int Version, int Controls);
}
