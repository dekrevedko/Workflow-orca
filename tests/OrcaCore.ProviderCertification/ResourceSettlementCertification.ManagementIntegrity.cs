using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementIntegrityAsync(Fixture f, Actor actor, ServiceProvider reader,
        ConfirmationEventView events, Func<IServiceCollection> services)
    {
        var diagnostics = reader.GetRequiredService<IDurableResourceLeaseDiagnostics>();
        var ownerToken = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
        var rivalCheckpoint = (await f.EventStore.LoadCheckpointAsync(f.Rival, f.Ct)).Value;
        var rivalLease = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(rivalCheckpoint.Payload).OwnedObligations, row => row.Kind == DurableOwnedObligationKind.Resource);
        var rivalToken = LeaseProtectionToken.Parse(rivalLease.ProtectionToken!);
        var intact = new List<DurableResourceLeaseObligationSnapshot>();
        await foreach (var row in diagnostics.EnumerateOutstandingAsync(f.Ct)) intact.Add(row);
        Assert.Contains(intact, row => row.ProtectionToken.Equals(ownerToken)); Assert.Contains(intact, row => row.ProtectionToken.Equals(rivalToken));
        var ordered = new[] { (Instance: f.Owner, Token: ownerToken), (Instance: f.Rival, Token: rivalToken) }
            .OrderBy(row => row.Instance.ToString(), StringComparer.Ordinal).ToArray();
        Assert.NotEqual(ordered[0].Instance, ordered[1].Instance);
        Assert.Equal(ordered[0].Token, intact[0].ProtectionToken);
        var target = ordered[1]; var original = (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value;
        var canonical = DurableExecutionEnvelopeV2.Deserialize(original.Payload);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
        {
            phase = "R07-integrity-native-eligible-order",
            earlier = new { InstanceId = ordered[0].Instance, ProtectionToken = ordered[0].Token },
            damagedTarget = new { InstanceId = target.Instance, ProtectionToken = target.Token }, intact
        }));
        foreach (var phase in new string?[] { "FuturePhase", null, "0", "2", "999", "held" })
        {
            var changed = canonical with { OwnedObligations = canonical.OwnedObligations.Select(row => row.ProtectionToken == target.Token.Value
                ? row with { LeasePhase = phase } : row).ToArray() };
            await ManagementPublishPayloadAsync(f, target.Instance, original, changed);
            try
            {
                var observed = (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value;
                var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct); var history = await f.EventStore.LoadTailAsync(new(target.Instance), StreamVersion.Empty, f.Ct);
                DurableResourceLeaseObligationSnapshot? returned = null;
                var beforeReads = events.FullReads.Count;
                var getError = await Record.ExceptionAsync(async () => { returned = await diagnostics.GetAsync(target.Token, f.Ct); });
                var afterGetReads = events.FullReads.Count; var emitted = false;
                await using var enumerator = diagnostics.EnumerateOutstandingAsync(f.Ct).GetAsyncEnumerator(f.Ct);
                var enumerationError = await Record.ExceptionAsync(async () => { emitted = await enumerator.MoveNextAsync(); });
                var afterEnumerationReads = events.FullReads.Count;
                DurableResourceLeaseObligationSnapshot? unknown = null;
                var unknownError = await Record.ExceptionAsync(async () => { unknown = await diagnostics.GetAsync(LeaseProtectionToken.Parse("r07-integrity-unknown"), f.Ct); });
                Assert.True(unknownError is null && unknown is null && events.FullReads.Count == afterEnumerationReads,
                    "R07.UnknownLookupRemainsTargetSelective:");
                Assert.Equal(observed.StreamVersion, (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value.StreamVersion);
                Assert.Equal(observed.Payload, (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value.Payload);
                Assert.Equal(g.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
                Assert.Equal(g.Record!.Payload.ToArray(), (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
                Assert.Equal(history.Select(row => row.EventId), (await f.EventStore.LoadTailAsync(new(target.Instance), StreamVersion.Empty, f.Ct)).Select(row => row.EventId));
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "R07-unsupported-phase-public-observation", injectedPhase = phase,
                    target = new { InstanceId = target.Instance, ProtectionToken = target.Token }, W = observed.StreamVersion.Value,
                    G = g.Version, returned, getError = getError?.Message, enumerationError = enumerationError?.Message, emitted,
                    beforeReads, afterGetReads, afterEnumerationReads, afterUnknownReads = events.FullReads.Count
                }));
                Assert.True(getError is InvalidOperationException && enumerationError is InvalidOperationException && !emitted &&
                    getError.Message == "A resource lease diagnostic has an unsupported phase." && enumerationError.Message == getError.Message,
                    "R07.UnsupportedPhaseFailsVisibly:" + (phase ?? "null"));
            }
            finally
            {
                var beforeRestore = (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value.StreamVersion;
                await ManagementPublishPayloadAsync(f, target.Instance, original, canonical);
                var restored = (await f.EventStore.LoadCheckpointAsync(target.Instance, f.Ct)).Value;
                Assert.Equal(beforeRestore.Value + 1, restored.StreamVersion.Value); Assert.Equal(original.Payload, restored.Payload);
                TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "R07-integrity-canonical-native-restore", injectedPhase = phase, InstanceId = target.Instance,
                    beforeRestore = beforeRestore.Value, afterRestore = restored.StreamVersion.Value,
                    payloadSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(restored.Payload))
                }));
            }
        }

        f.Clock.Advance(TimeSpan.FromHours(1)); await f.Pools.ExpireTicketsAsync(f.Clock.Now, f.Ct);
        var marked = await f.TicketsAsync(f.Owner); Assert.True(marked.Single(row => row.PoolName == "X").ReviewMarked);
        Assert.False(marked.Single(row => row.PoolName == "Y").ReviewMarked);
        var pools = await f.Pools.ListPoolsAsync(f.Ct); var y = marked.Single(row => row.PoolName == "Y");
        foreach (var field in new[] { "Id", "Pool", "AcquiredAt", "ExpiresAt", "Deadline", "Units", "Generation", "Fiber", "Scope", "Holder", "Instance" })
        {
            var foreign = field switch
            {
                "Id" => y with { TicketId = Guid.CreateVersion7() }, "Pool" => y with { PoolName = "X" },
                "AcquiredAt" => y with { AcquiredAt = y.AcquiredAt.AddTicks(1) },
                "ExpiresAt" => y with { ExpiresAt = (y.ExpiresAt ?? y.AcquiredAt).AddTicks(1) },
                "Deadline" => y with { ReviewDeadline = y.ReviewDeadline!.Value.AddTicks(1) },
                "Units" => y with { Count = y.Count + 1 }, "Generation" => y with { ProviderGeneration = y.ProviderGeneration + 1 },
                "Fiber" => y with { FiberId = new FiberId("foreign-" + y.FiberId!.Value) },
                "Scope" => y with { ScopeId = new ScopeId("foreign-scope") }, "Holder" => y with { HolderKey = y.HolderKey + "-foreign" },
                "Instance" => y with { HolderInstanceId = InstanceId.Parse(Guid.CreateVersion7().ToString()) },
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };
            foreign = foreign with { ReviewMarked = true };
            var view = new ManagementReceiptView(f.Pools, ownerToken)
            { PoolSample = pools.Select(pool => pool with { HeldTickets = pool.HeldTickets.Select(row => row.TicketId == y.TicketId ? foreign : row).ToArray() }).ToArray() };
            await using var observedReader = ManagementRoot(f, services, events, queryPools: view);
            await ReadManagementAsync(f, observedReader, ownerToken, "R07-foreign-current-ticket-" + field,
                observedEvents: events, reviewedGroup: (marked, "R07.ImmutableTicketMatchOwnsReviewMark:" + field));
            Assert.Equal(2, view.PoolSampleReads);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-foreign-current-ticket-consumed", field, originalY = y, foreign, view.PoolSampleReads }));
        }
        await ReadManagementAsync(f, reader, ownerToken, "R07-genuine-current-ticket-view-restored",
            reviewedGroup: (marked, "R07.GenuineCurrentTicketMarksRestored:"));

        var beforeLoss = await f.CheckpointAsync(); var beforeG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
        var release = await InstanceOwnerTests.UnderGrantAsync(f.EventStore, f.Owner,
            () => f.Pools.ReleaseAsync(new(f.Owner, f.Lease.HolderKey!, f.Clock.Now), f.Ct), f.Ct);
        Assert.Equal(marked, release.ReleasedTickets.OrderBy(row => row.PoolName)); Assert.Equal(f.Rival, Assert.Single(release.GrantedWaiters).HolderInstanceId);
        var receipt = (await f.Pools.GetReleaseEvidenceAsync(ownerToken, f.Ct)).Value; Assert.Null(receipt.ConfirmationId);
        Assert.Equal(f.Owner, receipt.HolderInstanceId); Assert.Equal(f.Lease.HolderKey, receipt.HolderKey); Assert.Equal(ownerToken, receipt.ProtectionToken);
        Assert.Equal(marked, receipt.ReleasedTickets.OrderBy(row => row.PoolName));
        Assert.Equal(beforeLoss.StreamVersion, (await f.CheckpointAsync()).StreamVersion); Assert.Equal(beforeLoss.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Equal(beforeG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        var rival = await f.TicketsAsync(f.Rival); Assert.Equal(new[] { "X", "Y" }, rival.Select(row => row.PoolName));
        Assert.Equal(2, rival.Select(row => row.TicketId).Distinct().Count());
        foreach (var row in rival)
        {
            var old = f.Original.Single(ticket => ticket.PoolName == row.PoolName); Assert.Equal(old.Count, row.Count);
            Assert.Equal(old.ProviderGeneration + 1, row.ProviderGeneration); Assert.DoesNotContain(f.Original, ticket => ticket.TicketId == row.TicketId);
            Assert.Equal(f.Rival, row.HolderInstanceId); Assert.Equal(rivalLease.HolderKey, row.HolderKey);
            Assert.Equal(rivalLease.FiberId, row.FiberId?.Value); Assert.Equal(rivalLease.ScopeId, row.ScopeId?.Value);
        }
        var lossHistory = await f.HistoryAsync();
        _ = await actor.Runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct);
        Assert.Equal(WorkflowInstanceStatus.Failed, (await f.CheckpointAsync()).Status);
        Assert.Equal("LeaseLost", ConfirmationLease(await f.CheckpointAsync(), ownerToken).LeasePhase);
        var nativeLoss = Assert.Single((await f.HistoryAsync()).Skip(lossHistory.Count).OfType<WorkflowStepFailedEvent>());
        Assert.StartsWith("WF-LEASE-LOST:", nativeLoss.ErrorSummary, StringComparison.Ordinal);
        var lost = await ReadManagementAsync(f, reader, ownerToken, "R07-real-ownership-loss-original-group", observedEvents: events);
        AssertManagementGroup(lost, f.Original, "R07.LeaseLostRetainsOriginalGroup:"); Assert.Null(lost.AcceptedConfirmationId);
        Assert.Equal(beforeG.Version + 1, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
        Assert.Equal(rival, await f.TicketsAsync(f.Rival)); Assert.Equal(0, f.OwnerCalls); Assert.Equal(0, f.RivalCalls); Assert.Empty(f.Physical);
    }

    private static async Task ManagementPublishPayloadAsync(Fixture f, InstanceId instance, CheckpointWrite original,
        DurableExecutionEnvelopeV2 envelope)
    {
        var current = (await f.EventStore.LoadCheckpointAsync(instance, f.Ct)).Value;
        Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(instance), ExpectedVersion = current.StreamVersion,
            Events = [new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = instance, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }],
            Checkpoint = original with { Payload = envelope.Serialize(), StreamVersion = new(current.StreamVersion.Value + 1) }
        }, f.Ct)).IsSuccess);
    }
}
