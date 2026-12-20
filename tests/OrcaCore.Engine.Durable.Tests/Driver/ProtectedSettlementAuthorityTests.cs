using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using Xunit;

namespace OrcaCore.Engine.Durable.Tests.Driver;

public sealed class ProtectedSettlementAuthorityTests
{
    private static readonly DateTimeOffset Origin = DateTimeOffset.UnixEpoch;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StopDoesNotSpinOnAnotherDueLease(bool blockedFirst)
    {
        var row = NewAuthority();
        var grant = row.Take(Guid.NewGuid(), "partition", Origin, InstanceControl.Cancellation)!;
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids) row.Settlements.Add(id, new(Origin, 0, null, row.Store));
        Assert.True(row.ElectStop(grant, InstanceControl.Cancellation, ids, Origin));
        var blocked = ids[blockedFirst ? 0 : 1];
        Assert.True(row.DeferSettlement(grant, blocked, row.Settlements[blocked], Origin, "unavailable"));
        Assert.True(row.Release(grant, Origin, true));
        var restored = Roundtrip(row);
        Assert.Equal(Origin.AddSeconds(1), restored.NextRecoveryAt);
        var replacement = restored.Take(Guid.NewGuid(), "partition", Origin.AddSeconds(1), InstanceControl.Termination)!;
        Assert.Equal(InstanceControl.Cancellation, replacement.Control);
        Assert.True(replacement.StopElected);
    }

    [Fact]
    public void FailureSurvivesRepeatedPrewriteOutageAndStaleCompletions()
    {
        var row = NewAuthority();
        var id = Guid.NewGuid();
        row.PendingFailure = true;
        row.WorkflowDeadline = Origin.AddSeconds(1);
        row.Settlements.Add(id, new(Origin, 0, null, row.Store));
        var now = Origin;
        foreach (var delay in new[] { 1, 2, 4, 8, 30, 30 })
        {
            var grant = row.Take(Guid.NewGuid(), "partition", now, InstanceControl.Termination, driving: true)!;
            Assert.Equal(InstanceControl.None, grant.Control);
            Assert.False(row.Admit(new(Guid.NewGuid(), grant, 0, "work", 1, false), now));
            var check = row.Settlements[id];
            Assert.True(row.DeferSettlement(grant, id, check, now, "unavailable"));
            Assert.False(row.DeferSettlement(grant, id, check, now, "unavailable"));
            Assert.True(row.Release(grant, now, true));
            row = Roundtrip(row);
            now = now.AddSeconds(delay);
            Assert.Equal(now, row.NextRecoveryAt);
            Assert.False(row.DeferSettlement(grant, id, row.Settlements[id], now, "unavailable"));
            Assert.Equal(row.Store, row.Settlements[id].Store);
        }
        var owner = row.Take(Guid.NewGuid(), "partition", now, InstanceControl.Deadline, driving: true)!;
        var instance = InstanceId.Parse(row.Instance.ToString());
        var result = new WorkflowTerminalEvent
        {
            EventId = EventId.Create(Guid.NewGuid().ToString()), InstanceId = instance, CommandId = CommandId.New(),
            CausationId = new CausationId(Guid.NewGuid()), OccurredAt = now, Status = WorkflowInstanceStatus.Failed
        };
        var batch = new ProviderCommitBatch
        {
            StreamId = new(instance), ExpectedVersion = new(9), Owner = owner, Events = [result],
            OwnerSettlementIntents = [], OwnerVerifiedSettlements = new Dictionary<Guid, long> { [id] = 5 }
        };
        Assert.False(row.Allows(batch, now));
        batch = batch with { OwnerVerifiedSettlements = new Dictionary<Guid, long> { [id] = 6 } };
        Assert.False(row.Allows(batch with { Events = [result with { Status = WorkflowInstanceStatus.TimedOut }] }, now));
        Assert.True(row.Allows(batch, now));
        row.Committed(batch);
        Assert.True(row.Terminal);
        Assert.Empty(row.Settlements);
        Assert.Equal(7, row.SettlementHistory.Count);
        Assert.Equal("published", row.SettlementHistory[^1].Outcome);
    }

    [Fact]
    public void OriginalPositionRejectsTruncationAndSameVersionSubstitution()
    {
        var original = new CheckpointWrite(InstanceId.Parse(Guid.NewGuid().ToString()), new StreamVersion(3), "application/json",
            """{"accepted":[1],"pending":[1]}"""u8.ToArray());
        var row = NewAuthority();
        row.ProtectedHead = ProtectedPosition.From(original);
        var inherited = Roundtrip(row).ProtectedHead!;
        Assert.True(inherited.Matches(original));
        Assert.False(inherited.Matches(original with { Payload = """{"accepted":[1],"pending":[]}"""u8.ToArray() }));
        Assert.False(inherited.Matches(original with { StreamVersion = new(2) }));
    }

    [Fact]
    public void PhysicalAndExternalDutiesKeepIndependentAgesEvenWhenTheCheckpointIsUnreadable()
    {
        var row = NewAuthority();
        var grant = row.Take(Guid.NewGuid(), "partition", Origin, InstanceControl.None)!;
        var invocation = new PhysicalDispatch(Guid.NewGuid(), grant, 0, "job", 1, true);
        var started = Origin.AddSeconds(1);
        Assert.True(row.Admit(invocation, started));
        var job = new DurableProtectedObservation(
            new(grant.Store, grant.Boot, grant.Epoch, grant.Revision, grant.ControlRevision,
                invocation.Id, Guid.NewGuid(), "job", 1, null, "occurrence"),
            "scheduler", 1, "digest", "Accepted", "job-id", "receipt", "incarnation");
        var envelope = TestEnvelopes.Envelope() with
        {
            OwnedObligations =
            [
                new DurableOwnedObligationState
                {
                    Kind = DurableOwnedObligationKind.Resource, ObligationId = "lease", FiberId = "root",
                    LeasePhase = "Held", RegistrationSequence = 1, ProtectedEffects = new([job], [job])
                }
            ]
        };
        row.Observe(Origin.AddMinutes(2));
        var observations = ProtectedSettlementTelemetry.Observe(row, envelope, []);
        Assert.Contains(("physical", (DateTimeOffset?)started), observations);
        Assert.Contains(("external", (DateTimeOffset?)started), observations);
        row.EvidenceCheckAt = row.Floor.AddSeconds(30);
        var damaged = ProtectedSettlementTelemetry.Observe(row, null, []);
        Assert.Contains(("blocked", (DateTimeOffset?)row.Floor), damaged);
        Assert.Contains(("physical", (DateTimeOffset?)started), damaged);
        Assert.DoesNotContain(damaged, d => d.State == "external");
    }

    private static InstanceAuthority NewAuthority() => new() { Store = Guid.NewGuid(), Instance = Guid.NewGuid() };
    private static InstanceAuthority Roundtrip(InstanceAuthority row) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(row, InstanceAuthorityJson.Default.InstanceAuthority),
            InstanceAuthorityJson.Default.InstanceAuthority)!;
}
