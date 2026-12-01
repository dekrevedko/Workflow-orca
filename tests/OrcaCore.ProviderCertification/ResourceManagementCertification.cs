using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ResourceManagementCertification
{
    // The reviewed initial subset; the remaining R07 schedules have no execution credit.
    public enum Case { FullView, AdmissionVisibility, ActivePartial, PoolStateAndCreation }
    public sealed class Schedules : TheoryData<Case>
    {
        public Schedules() { foreach (var schedule in Enum.GetValues<Case>()) Add(schedule); }
    }
    public static Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule) =>
        ResourceSettlementCertification.RunManagementAsync(services, providerType, schedule);
}
