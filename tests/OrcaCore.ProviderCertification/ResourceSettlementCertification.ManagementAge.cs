using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    private static async Task ManagementQuarantineAgeAsync(Fixture f, ServiceProvider reader,
        ConfirmationEventView events, Func<IServiceCollection> services, string? legacyMode = null)
    {
        var actor = f.Actor(); var failed = new TaskCompletionSource<NativeCut>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource<(NativeCut Cut, long PriorW, string PriorPhase, DateTimeOffset At)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepared = new ConcurrentDictionary<ProviderCommitBatch, (long W, string Phase)>(ReferenceEqualityComparer.Instance);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); f.Finally.Add(() => resume.TrySetResult());
        actor.Before = async (batch, ct) =>
        {
            if (f.Lease is null || batch.Checkpoint is not { } next) return;
            var after = DurableExecutionEnvelopeV2.Deserialize(next.Payload).OwnedObligations.SingleOrDefault(row => row.ProtectionToken == f.Lease.ProtectionToken);
            if (after?.LeasePhase != "Quarantined") return;
            var prior = (await f.EventStore.LoadCheckpointAsync(f.Owner, ct)).Value;
            var previous = ConfirmationLease(prior, LeaseProtectionToken.Parse(f.Lease.ProtectionToken!));
            if (prior.StreamVersion == batch.ExpectedVersion && previous.LeasePhase != "Quarantined")
                prepared.TryAdd(batch, (prior.StreamVersion.Value, previous.LeasePhase!));
        };
        actor.After = async (cut, ct) =>
        {
            if (f.Lease is null || cut.Batch.Checkpoint is not { } cp) return;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(cp.Payload);
            var lease = envelope.OwnedObligations.SingleOrDefault(row => row.ProtectionToken == f.Lease.ProtectionToken);
            if (lease?.LeasePhase == "Quarantined" && prepared.TryRemove(cut.Batch, out var prior))
            {
                Assert.NotEmpty(cut.Batch.Events);
                entered.TrySetResult((cut, prior.W, prior.Phase, cut.Batch.Events.Select(row => row.OccurredAt).Distinct().Single()));
            }
            // The pause is selected from the actual failed child, independently of the timestamp assertion.
            if (envelope.Fibers.Any(row => row.FiberId == f.Lease.FiberId && row.Phase == DurableFiberPhase.Failed) && failed.TrySetResult(cut))
                await resume.Task.WaitAsync(ct);
        };
        var running = StartOwnerAsync(f, actor, until: failed.Task);
        try
        {
            await AwaitSignalAsync(f, Task.WhenAll(f.FirstEntered.Task, f.TaskRegistered.Task), running, "R07.AgePhysicalChildEntered:");
            f.Clock.Advance(Timeout); await AwaitSignalAsync(f, f.TimeoutObserved.Task, running, "R07.AgePhysicalChildCancelled:");
            await QueueRivalAsync(f); f.FirstReturn.TrySetResult();
            await AwaitSignalAsync(f, failed.Task, running, "R07.AgeNativeFailedChildCut:");
            await InstanceOwnerTests.ExpireOwnerAsync(f.EventStore, f.Owner, f.Ct);
            Assert.True(entered.Task.IsCompletedSuccessfully, "R07.AgeFirstEntryNativeWitness:"); var firstEntry = await entered.Task;
            Assert.NotEqual("Quarantined", firstEntry.PriorPhase);
            Assert.Equal(firstEntry.PriorW, firstEntry.Cut.Batch.ExpectedVersion.Value);
            Assert.Equal(firstEntry.PriorW + firstEntry.Cut.Batch.Events.Count, firstEntry.Cut.W);
            var history = await f.HistoryAsync();
            Assert.Equal(firstEntry.Cut.Batch.Events.Select(row => row.EventId), history.Skip(checked((int)firstEntry.PriorW))
                .Take(firstEntry.Cut.Batch.Events.Count).Select(row => row.EventId));
            Assert.NotNull(f.FirstAuthorTask); await f.FirstAuthorTask.WaitAsync(f.Ct); Assert.True(f.FirstAuthorTask.IsCompleted);
            Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls); Assert.Equal(0, f.AfterMergeCalls);
            var checkpoint = await f.CheckpointAsync(); var entryProjection = Assert.Single(await f.ProjectionStore.ListLeaseRecoveryCandidatesAsync(f.Ct), row => row.InstanceId.Equals(f.Owner));
            var token = LeaseProtectionToken.Parse(f.Lease.ProtectionToken!);
            Assert.NotEqual(WorkflowInstanceStatus.Completed, checkpoint.Status); Assert.Equal("Quarantined", ConfirmationLease(checkpoint, token).LeasePhase);
            Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); Assert.Empty(await f.TicketsAsync(f.Rival));
            Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            var g = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "R07-first-Q-native-entry-witness", InstanceId = f.Owner, token,
                priorW = firstEntry.PriorW, priorPhase = firstEntry.PriorPhase, entryW = firstEntry.Cut.W, entryAt = firstEntry.At,
                events = firstEntry.Cut.Batch.Events.Select(row => new { type = row.GetType().FullName, row.EventId, row.OccurredAt }),
                currentW = checkpoint.StreamVersion.Value, entryProjection.UpdatedAt, G = g.Version, f.OwnerCalls, f.LiveCalls
            }));
            var first = await ReadManagementAsync(f, reader, token, "R07-Q-time-before-parent-progress", observedEvents: events);
            AssertManagementGroup(first, f.Original, "R07.AgeInitialFullGroup:");
            if (legacyMode is not null)
            {
                // The qualifier supplies an independent old serializer; ordinary runs retain a labelled controlled overlay.
                var raw = System.Text.Json.Nodes.JsonNode.Parse(checkpoint.Payload)!;
                var row = raw["ownedObligations"]!.AsArray().Single(node => node!["protectionToken"]!.GetValue<string>() == token.Value)!;
                if (legacyMode == "absent") row.AsObject().Remove("leaseQuarantinedAt");
                else row["leaseQuarantinedAt"] = null;
                var payload = System.Text.Encoding.UTF8.GetBytes(raw.ToJsonString());
                var oldPayload = legacyMode == "absent" ? await ManagementOldWriterRoundTripAsync(f, checkpoint, payload) : null;
                await ManagementPublishRawPayloadAsync(f, checkpoint, oldPayload ?? payload);
                var unknown = await ReadManagementAsync(f, reader, token, "R07-Q-legacy-before-parent-" + legacyMode, observedEvents: events);
                Assert.True(unknown.QuarantinedAt is null, "R07.LegacyQuarantineTimeUnknown:");
                AssertManagementGroup(unknown, f.Original, "R07.LegacyQFullOriginalGroup:");
                checkpoint = await f.CheckpointAsync();
                if (oldPayload is not null)
                {
                    // The historical writer predates contract and protected execution evidence.
                    // Prove the unbound frame parks before restoring the exact saved evidence.
                    var old = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                    Assert.Null(old.PlanBinding.ContractDigest);
                    Assert.Null(old.PlanBinding.ProtectedPolicyDigest);
                    var legacy = Assert.Single(old.OwnedObligations);
                    Assert.Null(legacy.ProtectedEffects);
                    Assert.Null(legacy.DependentFiberId);
                    Assert.Null(legacy.DependentScopeId);
                    var registered = actor.Definitions.ResolveBinding(old.PlanBinding.DefinitionId, old.PlanBinding.DefinitionVersion);
                    Assert.NotNull(registered);
                    Assert.Equal(old.PlanBinding.PlanFingerprint, registered.Fingerprint);
                    Assert.Equal(raw["planBinding"]!["contractDigest"]!.GetValue<string>(), registered.ContractDigest);
                    var parked = await AssertUnboundCheckpointParkedAsync(f, services, events, checkpoint);
                    var saved = DurableExecutionEnvelopeV2.Deserialize(payload);
                    Assert.Equal(saved.PlanBinding.ProtectedPolicyDigest, registered.ProtectedPolicyDigest);
                    var lease = Assert.Single(saved.OwnedObligations);
                    Assert.Equal(lease.ProtectionToken, legacy.ProtectionToken);
                    Assert.NotNull(lease.ProtectedEffects);
                    Assert.Equal("Uncertain", Assert.Single(lease.ProtectedEffects.Observations).Verdict);
                    Assert.Empty(lease.ProtectedEffects.PendingExternalWork);
                    var rebound = (old with
                    {
                        PlanBinding = old.PlanBinding with
                        {
                            ContractDigest = registered.ContractDigest,
                            ProtectedPolicyDigest = registered.ProtectedPolicyDigest
                        },
                        OwnedObligations = [legacy with
                        {
                            ProtectedEffects = lease.ProtectedEffects,
                            DependentFiberId = lease.DependentFiberId,
                            DependentScopeId = lease.DependentScopeId
                        }]
                    }).Serialize();
                    Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(raw, System.Text.Json.Nodes.JsonNode.Parse(rebound)),
                        "R07.ExactRebound: the rebound payload must equal the original without its quarantine timestamp");
                    await ManagementPublishRawPayloadAsync(f, checkpoint, rebound, parked);
                    var restored = await ReadManagementAsync(f, reader, token, "R07-Q-rebound-before-parent", observedEvents: events);
                    Assert.Null(restored.QuarantinedAt);
                    AssertManagementGroup(restored, f.Original, "R07.ReboundFullOriginalGroup:");
                    checkpoint = await f.CheckpointAsync();
                }
            }
            var elapsed = TimeSpan.FromMinutes(5); f.Clock.Advance(elapsed);
            await using var freshRoot = ManagementRoot(f, () => services().AddTransient(_ => new Body(f)).AddTransient(_ => new AfterMerge(f)), events);
            var fresh = freshRoot.GetRequiredService<DurableWorkflowRuntime>(); fresh.RegisterDefinition(f.OwnerDefinition);
            var takeover = await ProtectedLeaseVisits.DriveAsync(fresh, f.Owner, f.EventStore, f.Ct);
            Assert.True(takeover.Outcome == DurableSegmentOutcome.Terminal, $"Unfinished visit: {takeover}");
            Assert.Equal(WorkflowInstanceStatus.Completed, (await f.CheckpointAsync()).Status);
            Assert.Equal(1, f.MergeCalls); Assert.Equal(1, f.AfterMergeCalls); Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls);
            var after = await f.CheckpointAsync(); Assert.True(after.StreamVersion.Value > checkpoint.StreamVersion.Value);
            var laterProjection = Assert.Single(await f.ProjectionStore.ListLeaseRecoveryCandidatesAsync(f.Ct), row => row.InstanceId.Equals(f.Owner));
            var parentEvents = (await f.HistoryAsync()).Skip(checked((int)checkpoint.StreamVersion.Value)).ToArray();
            Assert.NotEmpty(parentEvents); Assert.Equal(f.Clock.Now, parentEvents.Max(row => row.OccurredAt));
            Assert.True(laterProjection.UpdatedAt > entryProjection.UpdatedAt); Assert.Equal(parentEvents.Max(row => row.OccurredAt), laterProjection.UpdatedAt);
            Assert.Equal(firstEntry.At + elapsed, laterProjection.UpdatedAt);
            Assert.Equal("Quarantined", ConfirmationLease(after, token).LeasePhase); Assert.Equal(f.Original, await f.TicketsAsync(f.Owner));
            Assert.Empty(await f.TicketsAsync(f.Rival)); Assert.False((await f.Pools.GetReleaseEvidenceAsync(token, f.Ct)).HasValue);
            Assert.Equal(g.Version, (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Version);
            Assert.Equal(g.Record!.Payload.ToArray(), (await f.Governance.LoadLatestAsync(f.Partition, f.Ct)).Record!.Payload.ToArray());
            var existing = await ReadManagementAsync(f, reader, token, "R07-Q-time-after-parent-existing-root", observedEvents: events);
            await using var cold = ManagementRoot(f, services, events, reusePools: false);
            var restarted = await ReadManagementAsync(f, cold, token, "R07-Q-time-after-parent-cold-root", observedEvents: events);
            AssertManagementGroup(existing, f.Original, "R07.AgeExistingRootFullGroup:"); AssertManagementGroup(restarted, f.Original, "R07.AgeColdRootFullGroup:");
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "R07-Q-time-native-discriminator", legacyMode, enteredAt = firstEntry.At, parentUpdatedAt = laterProjection.UpdatedAt,
                entryW = firstEntry.Cut.W, parentW = after.StreamVersion.Value, G = g.Version,
                firstTime = first.QuarantinedAt, existingTime = existing.QuarantinedAt, coldTime = restarted.QuarantinedAt,
                f.OwnerCalls, f.RivalCalls, f.LiveCalls, f.MergeCalls, f.AfterMergeCalls
            }));
            Assert.Equal(firstEntry.At, first.QuarantinedAt);
            Assert.True(legacyMode is null
                    ? existing.QuarantinedAt == firstEntry.At && restarted.QuarantinedAt == firstEntry.At
                    : existing.QuarantinedAt is null && restarted.QuarantinedAt is null,
                legacyMode is null ? "R07.QuarantineTimeTracksEntry: parent progress cannot replace the original quarantine entry time"
                    : "R07.LegacyQuarantineTimeUnknown: parent progress cannot invent an absent legacy time");
            Assert.Equal(legacyMode is null ? firstEntry.At : (DateTimeOffset?)null, ConfirmationLease(after, token).LeaseQuarantinedAt);
        }
        finally
        {
            f.FirstReturn.TrySetResult(); f.SecondReturn.TrySetResult(); resume.TrySetResult();
            await running.WaitAsync(f.Ct);
        }
        // A legacy writer failure must not be masked by a missing parent merge.
        Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls); Assert.Equal(1, f.MergeCalls); Assert.Equal(1, f.AfterMergeCalls);
    }

    private static async Task<byte[]> ManagementOldWriterRoundTripAsync(Fixture f, CheckpointWrite checkpoint, byte[] expected)
    {
        var historical = System.Text.Json.Nodes.JsonNode.Parse(expected)!;
        var binding = historical["planBinding"]!.AsObject();
        foreach (var key in new[] { "contractDigest", "protectedPolicyDigest" })
        {
            Assert.Matches("^[0-9a-f]{64}$", binding[key]!.GetValue<string>());
            Assert.True(binding.Remove(key));
        }
        var lease = Assert.Single(historical["ownedObligations"]!.AsArray())!.AsObject();
        foreach (var key in new[] { "payloadSchemaDigest", "waitProofDigest" })
        {
            Assert.Null(lease[key]);
            Assert.True(lease.Remove(key));
        }
        Assert.Equal(lease["fiberId"]!.GetValue<string>(), lease["dependentFiberId"]!.GetValue<string>());
        Assert.Equal(lease["scopeId"]!.GetValue<string>(), lease["dependentScopeId"]!.GetValue<string>());
        Assert.True(lease.Remove("dependentFiberId"));
        Assert.True(lease.Remove("dependentScopeId"));
        Assert.True(lease.Remove("protectedEffects"));
        var worker = Environment.GetEnvironmentVariable("ORCA_R07_OLD_PROTOCOL_WORKER");
        if (string.IsNullOrWhiteSpace(worker))
        {
            TestContext.Current.TestOutputHelper!.WriteLine("R07 legacy absent time: controlled wire overlay, no old-binary execution claimed.");
            return System.Text.Encoding.UTF8.GetBytes(historical.ToJsonString());
        }
        var directory = Path.Combine(Environment.GetEnvironmentVariable("ORCA_R07_OUTPUT") ?? Path.GetTempPath(), "old-protocol-" + Guid.CreateVersion7().ToString("N"));
        Directory.CreateDirectory(directory); var input = Path.Combine(directory, "new-Q.json"); var output = Path.Combine(directory, "old-rewritten-Q.json");
        await File.WriteAllBytesAsync(input, checkpoint.Payload, f.Ct);
        var nonce = Guid.CreateVersion7().ToString("N");
        var workerPath = Path.GetFullPath(worker);
        var workerSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(workerPath, f.Ct)));
        var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { workerPath, input, output, nonce }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the pinned old protocol serializer.");
        Task<string> stdout = Task.FromResult(string.Empty), stderr = Task.FromResult(string.Empty);
        try
        {
            stdout = process.StandardOutput.ReadToEndAsync(); stderr = process.StandardError.ReadToEndAsync();
            await File.WriteAllTextAsync(Path.Combine(directory, "worker.launch.json"), JsonSerializer.Serialize(new
            { workerPath, workerSha256, workerPid = process.Id, controllerPid = Environment.ProcessId, nonce, input, output }), f.Ct);
            await process.WaitForExitAsync(f.Ct);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
            await Task.WhenAll(stdout, stderr);
        }
        var receipt = await stdout; var error = await stderr;
        await File.WriteAllTextAsync(Path.Combine(directory, "worker.stdout.json"), receipt, f.Ct);
        await File.WriteAllTextAsync(Path.Combine(directory, "worker.stderr.log"), error, f.Ct);
        await File.WriteAllTextAsync(Path.Combine(directory, "worker.exit"), process.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n", f.Ct);
        Assert.True(process.ExitCode == 0, "R07.OldProtocolNativeRoundtrip: " + error);
        using var proof = JsonDocument.Parse(receipt); Assert.True(proof.RootElement.GetProperty("memberAbsent").GetBoolean());
        Assert.True(process.Id == proof.RootElement.GetProperty("workerPid").GetInt32() && process.Id != Environment.ProcessId &&
            nonce == proof.RootElement.GetProperty("nonce").GetString(), "R07.OldProtocolProcessIdentity:");
        Assert.Equal(workerPath, Path.GetFullPath(proof.RootElement.GetProperty("worker").GetProperty("path").GetString()!));
        Assert.Equal(workerSha256, proof.RootElement.GetProperty("worker").GetProperty("sha256").GetString());
        var payload = await File.ReadAllBytesAsync(output, f.Ct);
        Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(historical, System.Text.Json.Nodes.JsonNode.Parse(payload)),
            "R07.OldWriterExactHistoricalFields:");
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-actual-old-writer-native-parent-chain", directory,
            proof = proof.RootElement, W = checkpoint.StreamVersion.Value, f.Owner, token = f.Lease.ProtectionToken }));
        return payload;
    }

    private static async Task<StreamVersion> AssertUnboundCheckpointParkedAsync(Fixture f, Func<IServiceCollection> services,
        ConfirmationEventView events, CheckpointWrite checkpoint)
    {
        await using var root = ManagementRoot(f, () => services().AddTransient(_ => new Body(f)).AddTransient(_ => new AfterMerge(f)), events);
        var runtime = root.GetRequiredService<DurableWorkflowRuntime>();
        runtime.RegisterDefinition(f.OwnerDefinition);
        Assert.Equal(DurableSegmentOutcome.Parked, (await runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct)).Outcome);
        var parked = await new DurableAggregateLoader(f.EventStore).LoadAsync(f.Owner, f.Ct);
        Assert.Equal(DurableParkReason.VersionBinding, parked.ParkReason);
        var fact = Assert.IsType<WorkflowParkedEvent>(Assert.Single((await f.HistoryAsync()).Skip(checked((int)checkpoint.StreamVersion.Value))));
        Assert.Equal(DurableParkReason.VersionBinding, fact.Reason);
        Assert.Equal(checkpoint.StreamVersion.Value + 1, parked.StreamVersion.Value);
        Assert.Equal(DurableCommandOutcome.NoOp, (await runtime.RearmAsync(f.Owner, new(parked.StreamVersion), f.Ct)).Outcome);
        Assert.Equal(DurableSegmentOutcome.Parked, (await runtime.DriveAsync(f.Owner, DurableDriveMode.Required, f.Ct)).Outcome);
        Assert.Equal(parked.StreamVersion, await f.VersionAsync());
        Assert.Equal(checkpoint.Payload, (await f.CheckpointAsync()).Payload);
        Assert.Equal(1, f.OwnerCalls); Assert.Equal(0, f.LiveCalls);
        Assert.Equal(0, f.MergeCalls); Assert.Equal(0, f.AfterMergeCalls);
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
        {
            phase = "R07-Q-unbound-parked", InstanceId = f.Owner, checkpointW = checkpoint.StreamVersion.Value,
            W = parked.StreamVersion.Value, reason = fact.Reason.ToString(), f.OwnerCalls, f.LiveCalls, f.MergeCalls, f.AfterMergeCalls
        }));
        return parked.StreamVersion;
    }

    private static async Task ManagementPublishRawPayloadAsync(Fixture f, CheckpointWrite checkpoint, byte[] payload,
        StreamVersion? parked = null)
    {
        // This is a fixture-only operator migration, never an implicit runtime re-arm.
        var expected = parked ?? checkpoint.StreamVersion;
        WorkflowEvent change = parked is null
            ? new WorkflowExecutionPositionChangedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now }
            : new WorkflowUnparkedEvent { EventId = EventId.Create(Guid.CreateVersion7().ToString()),
                InstanceId = f.Owner, CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = f.Clock.Now };
        Assert.True((await InstanceOwnerTests.AppendProtectedFixtureAsync(f.EventStore, new ProviderCommitBatch
        {
            StreamId = new(f.Owner), ExpectedVersion = expected,
            Events = [change],
            Checkpoint = checkpoint with { Payload = payload, StreamVersion = new(expected.Value + 1) }
        }, f.Ct)).IsSuccess);
        Assert.Equal(payload, (await f.CheckpointAsync()).Payload);
    }

    private static async Task ManagementWorkflowTimeoutStampAsync(Func<IServiceCollection> services, Type? providerType, CancellationToken ct)
    {
        await using var f = new Fixture(services, ct, Case.TerminationRetiresReadyAdmission, TimeSpan.FromHours(2));
        await f.InitializeAsync(providerType); var actor = f.Actor(); await PrepareRequiredAdmissionAsync(f, actor);
        var checkpoint = await f.CheckpointAsync(); var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var deadline = f.Clock.Now + TimeSpan.FromMinutes(1);
        await ManagementPublishPayloadAsync(f, f.Owner, checkpoint, envelope with { WorkflowDeadline = deadline });
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await actor.Runtime.DriveAsync(f.Owner, ct);
        var after = await f.CheckpointAsync(); Assert.Equal(WorkflowInstanceStatus.TimedOut, after.Status);
        var lease = ConfirmationLease(after, LeaseProtectionToken.Parse(f.Lease.ProtectionToken!));
        Assert.Equal("Quarantined", lease.LeasePhase);
        var occurredAt = f.QuarantineEntries[f.Lease.ProtectionToken!].At;
        Assert.True(occurredAt > deadline, "R07.WorkflowTimeoutHandledAfterDeadline:");
        Assert.Equal(f.Clock.Now, occurredAt); Assert.Equal(occurredAt, lease.LeaseQuarantinedAt);
        Assert.Equal(f.Original, await f.TicketsAsync(f.Owner)); Assert.Equal(0, f.OwnerCalls); Assert.Empty(f.Physical);
        await f.ObserveAsync("R07-workflow-timeout-native-Q-stamp");
    }
}
