using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ResourceConfirmationCertification
{
    // Initial native baseline subset. The other five reviewed schedules remain unqualified.
    public enum Case { FullReleased, PartialReleased, MatchingPartialReceipt }
    public sealed class Schedules : TheoryData<Case>
    {
        public Schedules() { foreach (var schedule in Enum.GetValues<Case>()) Add(schedule); }
    }

    public static Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule) =>
        ResourceSettlementCertification.RunConfirmationAsync(services, providerType, schedule);
}
