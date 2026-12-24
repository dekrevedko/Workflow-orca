using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;
using static OrcaCore.Engine.Durable.Driver.ConfirmationSignal;
using static OrcaCore.Engine.Durable.Driver.ConfirmationState;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class LeaseConfirmationTransitionTests
{
    [Fact]
    public void OnlyPendingRepairCanDeferAndCompletedAttemptsHaveNoOutgoingEdges()
    {
        Dictionary<(ConfirmationState, ConfirmationSignal), ConfirmationState> allowed = new()
        {
            [(PendingRepair, Committed)] = Published,
            [(PendingRepair, OwnerBusy)] = Deferred,
            [(PendingRepair, StopPending)] = Deferred,
            [(PendingRepair, Stale)] = Reload,
            [(CorrectingLegacyId, Committed)] = Published,
            [(CorrectingLegacyId, Stale)] = Reload
        };
        foreach (var state in Enum.GetValues<ConfirmationState>())
        foreach (var signal in Enum.GetValues<ConfirmationSignal>())
        {
            var permitted = allowed.TryGetValue((state, signal), out var expected);
            Assert.Equal(permitted, LeaseConfirmationTransitions.CanTransition(state, signal, out var actual));
            if (permitted) Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void OnlyQuarantineCanRequestReleaseAndSeeingTheWinnerDoesNotWinAgain()
    {
        foreach (var phase in Enum.GetNames<DurableLeaseObligationPhase>().Append(null))
        {
            Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed,
                LeaseConfirmationTransitions.CheckLifecycle(phase, true));
            ProtectedWorkStopConfirmationStatus? expected = phase switch
            {
                "Quarantined" => null,
                "Released" or null => ProtectedWorkStopConfirmationStatus.TokenNotFound,
                _ => ProtectedWorkStopConfirmationStatus.NotConfirmable
            };
            Assert.Equal(expected, LeaseConfirmationTransitions.CheckLifecycle(phase, false));
        }
        Assert.Equal(ProtectedWorkStopConfirmationStatus.Released, LeaseConfirmationTransitions.Accepted(true));
        Assert.Equal(ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, LeaseConfirmationTransitions.Accepted(false));
    }
}
