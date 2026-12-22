using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;
namespace OrcaCore.ProviderCertification;

[CollectionDefinition("Lease reconciliation telemetry", DisableParallelization = true)]
public sealed class LeaseReconciliationTelemetryCollection;

[Collection("Lease reconciliation telemetry")]
public sealed class InMemoryGovernanceLiveTests
{
    [Theory]
    [Trait("AC", "AC-650")]
    [ClassData<DurableResourceGrantRaceCertification.LiveSchedules>]
    public Task Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase scenario) =>
        Run(f => DurableResourceGrantRaceCertification.LiveOwnershipAsync(f, null, scenario));

    [Fact]
    public async Task ReconciliationCounterMeasuresAtomicGroupsAndDoesNotRecountConfirmedReleases()
    {
        var measurements = new ConcurrentQueue<(long Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == OrcaCoreDiagnostics.DurableSourceName &&
                    instrument.Name == OrcaCoreMetrics.ResourcePoolReconciliations)
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => measurements.Enqueue((value, tags.ToArray())));
        listener.Start();

        // This schedule calls confirmation twice, observing Released then AlreadyConfirmed.
        await Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase.CancelBody90);
        AssertPair("confirmation_release");
        measurements.Clear();
        await Governance_LiveOwnership(DurableResourceGrantRaceCertification.LiveCase.CancelWait105And127);
        AssertPair("not_confirmable");
        measurements.Clear();
        await Run(f => ResourceOwnershipCertification.RunAsync(f, null, ResourceOwnershipCertification.Case.ReviewMarkReplay));
        AssertPair("owner_active", repeated: true);
        measurements.Clear();
        await Run(f => ResourceOwnershipCertification.RunAsync(f, null, ResourceOwnershipCertification.Case.PartialCacheMissingSecond));
        AssertPair("lease_lost");
        measurements.Clear();
        await Run(f => ResourceConfirmationCertification.RunAsync(f, null, ResourceConfirmationCertification.Case.StartupGap));
        AssertPair("held_ambiguous", repeated: true);
        AssertPair("recovered_release");
        Assert.DoesNotContain(measurements, row => row.Tags.Any(tag => Equals(tag.Value, "confirmation_release")));

        void AssertPair(string result, bool repeated = false)
        {
            var pools = new List<string>();
            foreach (var row in measurements)
            {
                Assert.Equal(1, row.Value);
                Assert.Equal(2, row.Tags.Length);
                var pool = Assert.IsType<string>(Assert.Single(row.Tags, tag => tag.Key == "pool.name").Value);
                var outcome = Assert.IsType<string>(Assert.Single(row.Tags, tag => tag.Key == "result").Value);
                Assert.Contains(pool, new[] { "X", "Y" });
                Assert.Contains(outcome, new[] { "owner_active", "held_ambiguous", "lease_lost",
                    "not_confirmable", "confirmation_release", "recovered_release" });
                if (outcome == result) pools.Add(pool);
            }

            Assert.Contains("X", pools);
            Assert.Equal(pools.Count(name => name == "X"), pools.Count(name => name == "Y"));
            if (!repeated) Assert.Equal(2, pools.Count);
        }
    }

    private static async Task Run(Func<Func<IServiceCollection>, Task> scenario)
    {
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflow = backing.GetRequiredService<IWorkflowEventStore>(); var governance = backing.GetRequiredService<IDurableResourceGovernanceStore>();
        await scenario(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance));
    }
}
