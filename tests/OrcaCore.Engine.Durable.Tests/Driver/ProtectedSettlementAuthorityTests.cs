using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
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
    [Trait("AC", "AC-675")]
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
    [Trait("AC", "AC-675")]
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

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DiagnosticReadRechecksAConcurrentSiblingCommitAndRejectsPersistentSubstitution(
        bool pointLookup, bool corrupt)
    {
        using var store = new InMemoryWorkflowProvider();
        var authority = (IInstanceAuthorityStore)store.Events;
        var envelope = TestEnvelopes.Envelope() with
        {
            OwnedObligations =
            [
                new DurableOwnedObligationState
                {
                    Kind = DurableOwnedObligationKind.Resource, ObligationId = "lease", FiberId = "root",
                    LeasePhase = "Held", RegistrationSequence = 1, ProtectionToken = "crane"
                }
            ]
        };
        var id = envelope.InstanceId;
        var first = new CheckpointWrite(id, new(3), DurableExecutionEnvelopeV2.ContentType, envelope.Serialize());
        var after = first with { StreamVersion = new(4), Payload = (envelope with { StatePayload = [4] }).Serialize() };
        var ct = TestContext.Current.CancellationToken;
        await authority.UpdateAuthorityAsync(id.Value, (row, now) =>
        {
            row.Settlements.Add(Guid.NewGuid(), new(now, 0, null, row.Store));
            return row.ProtectedHead = ProtectedPosition.From(after);
        }, ct);
        var reads = 0;
        var duties = new List<(string State, DateTimeOffset? Since)>();
        var observed = await DurableResourceLeaseDiagnostics.ObserveAsync(id, first, authority, (_, _) =>
        {
            reads++;
            return Task.FromResult(Option<CheckpointWrite>.Some(corrupt ? after with { Payload = first.Payload } : after));
        }, pointLookup ? null : duties, pointLookup ? "crane" : null, ct);
        if (corrupt)
        {
            Assert.Null(observed.Envelope);
            Assert.InRange(reads, 1, 3);
        }
        else
        {
            Assert.Equal(1, reads);
            Assert.Equal(after, observed.Checkpoint);
            Assert.Equal("crane", Assert.Single(observed.Envelope!.OwnedObligations).ProtectionToken);
            Assert.Equal(4, Assert.Single(observed.Envelope.StatePayload));
        }
        if (!pointLookup) Assert.Equal("pending", Assert.Single(duties).State);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("invalid")]
    [InlineData("truncated")]
    public async Task MalformedUnpinnedPositionsCannotGrantInspectionOrExecution(string fault)
    {
        using var store = new InMemoryWorkflowProvider();
        var runtime = new DurableCommandRuntime(store.Events);
        var envelope = TestEnvelopes.Envelope();
        var id = envelope.InstanceId;
        var data = System.Text.Json.Nodes.JsonNode.Parse(envelope.Serialize())!;
        data["instanceId"] = fault == "null" ? null : "invalid";
        var checkpoint = new CheckpointWrite(id, new(3), DurableExecutionEnvelopeV2.ContentType,
            fault == "truncated" ? "{"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(data));
        var ct = TestContext.Current.CancellationToken;
        var observed = await DurableResourceLeaseDiagnostics.ObserveAsync(id, checkpoint, runtime.Authority,
            (_, _) => throw new InvalidOperationException(), [], null, ct);
        Assert.Null(observed.Envelope);
        await using var owner = await DurableInstanceOwner.TryTakeAsync(runtime, id, InstanceControl.None, ct);
        Assert.NotNull(owner);
        Assert.False(await owner.VerifyInheritedPositionAsync(checkpoint, ct));
        Assert.NotNull(await runtime.Authority!.UpdateAuthorityAsync(id.Value, (row, _) => row.EvidenceCheckAt, ct));
    }

    [Fact]
    public async Task MissingProtectionRecordBlocksInspectionAndTakeoverUntilTheExactRecordIsRestored()
    {
        using var store = new InMemoryWorkflowProvider();
        var runtime = new DurableCommandRuntime(store.Events);
        var envelope = TestEnvelopes.Envelope() with
        {
            OwnedObligations =
            [
                new DurableOwnedObligationState
                {
                    Kind = DurableOwnedObligationKind.Resource, ObligationId = "lease", FiberId = "root",
                    LeasePhase = "Held", RegistrationSequence = 1, ProtectionToken = "crane"
                }
            ]
        };
        var id = envelope.InstanceId;
        var checkpoint = new CheckpointWrite(id, new(3), DurableExecutionEnvelopeV2.ContentType, envelope.Serialize());
        var ct = TestContext.Current.CancellationToken;
        var observation = await DurableResourceLeaseDiagnostics.ObserveAsync(id, checkpoint, runtime.Authority,
            (_, _) => Task.FromResult(Option<CheckpointWrite>.Some(checkpoint)), null, "crane", ct);
        Assert.Null(observation.Envelope);
        await using (var owner = await DurableInstanceOwner.TryTakeAsync(runtime, id, InstanceControl.None, ct))
        {
            Assert.NotNull(owner);
            Assert.False(await owner.VerifyInheritedPositionAsync(checkpoint, ct));
        }
        var blocked = await runtime.Authority!.UpdateAuthorityAsync(id.Value, (row, _) =>
        {
            row.ProtectedHead = ProtectedPosition.From(checkpoint);
            return row.EvidenceCheckAt;
        }, ct);
        Assert.NotNull(blocked);
        await using var replacement = await DurableInstanceOwner.TryTakeAsync(runtime, id, InstanceControl.None, ct);
        Assert.NotNull(replacement);
        Assert.True(await replacement.VerifyInheritedPositionAsync(checkpoint, ct));
        Assert.Null(await runtime.Authority.UpdateAuthorityAsync(id.Value, (row, _) => row.EvidenceCheckAt, ct));
    }

    private static InstanceAuthority NewAuthority() => new() { Store = Guid.NewGuid(), Instance = Guid.NewGuid() };
    private static InstanceAuthority Roundtrip(InstanceAuthority row) =>
        JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(row, InstanceAuthorityJson.Default.InstanceAuthority),
            InstanceAuthorityJson.Default.InstanceAuthority)!;
}
