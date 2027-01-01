using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ResourceConfirmationCertification
{
    public enum Case { FullReleased, EmptyAlreadyConfirmed, PartialReleased, PartialConfirmerRace,
        MatchingPartialReceipt, WrongStableTicket, StartupGap, NoIndependentAuthority, ParentAdvancesDuringConfirmation }
    public sealed class Schedules : TheoryData<Case>
    {
        public Schedules() { foreach (var schedule in Enum.GetValues<Case>()) Add(schedule); }
    }

    public static Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule) =>
        schedule == Case.ParentAdvancesDuringConfirmation
            ? ResourceSettlementCertification.RunLiveConfirmationAsync(services, providerType, advanceParent: true)
            : ResourceSettlementCertification.RunConfirmationAsync(services, providerType, schedule);
}
