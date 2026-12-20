using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    public static async Task OldBinaryCompatibilityAsync(string oldHostingPath)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var backing = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var workflows = backing.GetRequiredService<IWorkflowEventStore>();
        var governance = backing.GetRequiredService<OrcaCore.Provider.Abstractions.ResourceGovernance.IDurableResourceGovernanceStore>();
        await using var f = new Fixture(() => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflows.GetType(), workflows).AddSingleton(governance.GetType(), governance), ct);
        await f.InitializeAsync(null);
        var gate = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
        await Assert.ThrowsAsync<Cut>(() => f.Runtime(f.Host, gate).StartOrGetAsync<string, int>(f.Partition.Value + "-old-reader",
            f.Definition.DefinitionId, f.Definition.DefinitionVersion, "start", ct));
        await f.BindAsync(gate.Facts[0]);
        var originalConfirmation = gate.Facts[^1];
        var before = await governance.LoadLatestAsync(f.Partition, ct);
        var context = new OldHostingContext(Path.GetDirectoryName(Path.GetFullPath(oldHostingPath))!);
        try
        {
            var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(oldHostingPath));
            var optionsType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolOptions", true)!;
            var definitionType = assembly.GetType("OrcaCore.Hosting.DurableResourcePoolDefinition", true)!;
            var options = Activator.CreateInstance(optionsType)!;
            optionsType.GetProperty("PartitionId")!.SetValue(options, f.Partition);
            var definitions = Array.CreateInstance(definitionType, 2);
            definitions.SetValue(definitionType.GetMethod("Create")!.Invoke(null, [ResourcePoolName.Create("X"), 2, TimeSpan.FromHours(1)]), 0);
            definitions.SetValue(definitionType.GetMethod("Create")!.Invoke(null, [ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(2)]), 1);
            optionsType.GetProperty("Pools")!.SetValue(options, definitions);
            var aggregateType = assembly.GetType("OrcaCore.Hosting.ResourceLeases.SerializedResourceGovernanceAggregate", true)!;
            var old = (IResourcePoolStore)Activator.CreateInstance(aggregateType,
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
                [governance, options, workflows, TimeProvider.System], null)!;
            Assert.Equal(f.Original, (await old.ListPoolsAsync(ct)).SelectMany(pool => pool.HeldTickets).OrderBy(t => t.PoolName));
            AssertHead(before, await governance.LoadLatestAsync(f.Partition, ct), "R03.ActualOldReaderReadOnly");
            // This is an actual pre-R03 writer, not a fixture deleting unknown JSON.
            await old.ExpireTicketsAsync(DateTimeOffset.UtcNow.AddMinutes(90), ct);
            var written = await governance.LoadLatestAsync(f.Partition, ct);
            Assert.Equal(before.Version + 1, written.Version);
            using (var raw = JsonDocument.Parse(written.Record!.Payload))
            {
                var state = raw.RootElement.GetProperty("State");
                Assert.False(state.TryGetProperty("ReservationProvenance", out _));
                Assert.False(state.TryGetProperty("OwnershipConfirmations", out _));
            }
            var retained = await f.TicketsAsync();
            Assert.Equal(f.Original.Select(t => t.TicketId), retained.Select(t => t.TicketId));
            Assert.True(retained.Single(t => t.PoolName == "X").ReviewMarked);
            Assert.False(retained.Single(t => t.PoolName == "Y").ReviewMarked);
            // The old writer dropped proof. Only the current workflow owner can
            // re-confirm it. Preserve the exact old binary and all history checks.
            var confirmed = await InstanceOwnerTests.UnderGrantAsync(f.Events, f.Instance, () =>
                f.Ownership.ConfirmOwnershipAsync(f.Owner, f.Checkpoint.StreamVersion.Value, f.Original, ct).AsTask(), ct);
            Assert.NotNull(confirmed); Assert.True(confirmed.Created);
            Assert.Equal(written.Version + 1, confirmed.Proof.Position.Version);
            Assert.True(confirmed.Proof.Position.Version > originalConfirmation.GovernanceVersion);
            Assert.Equal(0, f.Body.Calls);
            TestContext.Current.TestOutputHelper?.WriteLine(JsonSerializer.Serialize(new
            {
                oldHostingSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(oldHostingPath))).ToLowerInvariant(),
                oldReaderPreservedHead = before.Version, actualOldWriterHead = written.Version,
                priorConfirmationG = originalConfirmation.GovernanceVersion, freshConfirmationG = confirmed.Proof.Position.Version,
                oldWriterDroppedProof = true, rollingUpgradeQualified = false, retainedTickets = retained
            }));
        }
        finally { context.Unload(); }
    }

    private sealed class OldHostingContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name is "OrcaCore.Durable.Hosting" or "OrcaCore.Engine.Durable")
                return LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll"));
            return Default.Assemblies.FirstOrDefault(assembly => AssemblyName.ReferenceMatchesDefinition(assembly.GetName(), name));
        }
    }
}

public sealed class ResourceOwnershipOldBinaryTests
{
    public static bool HasOldBinary => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ORCA_R03_OLD_HOSTING_PATH"));
    [Fact(Explicit = true, SkipUnless = nameof(HasOldBinary), Skip = "Invoked by R03 compatibility qualification with a pinned clean historical build.")]
    public Task ActualOldReaderAndWriter() => ResourceOwnershipCertification.OldBinaryCompatibilityAsync(Environment.GetEnvironmentVariable("ORCA_R03_OLD_HOSTING_PATH")!);
}
