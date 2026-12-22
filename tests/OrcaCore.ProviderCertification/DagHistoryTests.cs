using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    [Trait("AC", "AC-679")]
    public sealed partial class DagHistoryTests
    {
        [Theory]
        [InlineData("success")]
        [InlineData("mapping")]
        [InlineData("child-failure")]
        [InlineData("child-cancel")]
        [InlineData("cancellation")]
        public async Task EveryCommittedPrefixMatchesTheLiveCheckpointAndOriginalReceipts(string scenario)
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var committed = new List<ProviderCommitBatch>();
            foreach (var batch in History(scenario))
            {
                var turn = await Commit(store, batch, token);
                committed.Add(turn);
                var checkpoint = (await store.LoadDagRunCheckpointAsync(turn.StreamId, token)).Value;
                var rows = committed.SelectMany(Rows).ToArray();
                using var fold = new DagRunHistoryVerifier(checkpoint.RunId, checkpoint.StreamVersion.Value,
                    checkpoint.Sha256, false);
                foreach (var row in rows) Assert.True(fold.Add(row));
                Assert.Equal(DagVerificationStatus.Verified, fold.Complete(committed.Count).Status);
                Assert.Equal(checkpoint.Payload, fold.CheckpointBytes);
                Assert.Equal(JsonSerializer.Serialize(Snapshot(batch), Json), JsonSerializer.Serialize(fold.Snapshot, Json));
                if (scenario == "success" && fold.Snapshot.Nodes[0].State == DagNodeStateV1.Succeeded)
                {
                    Assert.Equal("null"u8.ToArray(), fold.Snapshot.Nodes[0].Output!.Bytes);
                    Assert.Null(fold.Snapshot.Nodes[1].Output);
                }

#if ORCACORE_DAG_MAINTENANCE
                var image = Capture(store, checkpoint.RunId);
                var verified = Inspect(store, checkpoint.RunId, image);
                Assert.Equal(DagVerificationStatus.Verified, verified.Status);
                Assert.Equal(64, verified.Plan!.Length);
                Assert.Equal(verified, Inspect(store, checkpoint.RunId, image));
#endif
            }

            foreach (var old in committed)
            {
                // Retry the same operation with the original, now stale, fence after terminal closure.
                var receipt = await store.AppendAsync(old, token);
                Assert.Equal(old.DagRun!.Checkpoint.StreamVersion, receipt.Value.NewVersion);
            }
            var last = committed[^1];
            var tail = await store.LoadDagRunTailAsync(last.StreamId, StreamVersion.Empty, token);
            Assert.Equal(committed.SelectMany(c => c.DagRun!.Records).Select(DagRunRecordCodecV1.Serialize),
                tail.Select(DagRunRecordCodecV1.Serialize));
        }

        [Fact]
        public async Task LaterAdmissionCannotHideAChildAssignedBeforeAuthorization()
        {
            var token = TestContext.Current.CancellationToken;
            var history = History("success");
            var ready = Snapshot(history[2]);
            var admission = Snapshot(history[3]);
            var child = admission.Nodes[1].ChildInstanceId;
            Assert.NotNull(child);
            var join = Assert.Single(history[2].DagRun!.Records);
            var premature = join with
            {
                ChangedNodes = [join.ChangedNodes[0], join.ChangedNodes[1] with { ChildInstanceId = child }]
            };
            var prefix = ready with { Nodes = [ready.Nodes[0], ready.Nodes[1] with { ChildInstanceId = child }] };
            history[2] = Batch(prefix, [premature], null, []);

            // The same child is admitted at v4, so the reduced final checkpoint still matches.
            // The v3 checkpoint, however, could never have passed the live append rules.
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            await Commit(store, history[0], token);
            await Commit(store, history[1], token);
            var lease = await store.AcquireDagRunLeaseAsync(
                Request(ready.RunId) with { Purpose = DagRunLeasePurposeV1.ChildJoin }, token);
            var append = history[2] with { DagRun = history[2].DagRun! with { Fence = lease.Fence } };
            var rejected = await store.AppendAsync(append, token);
            Assert.True(rejected.IsFailure);
            Assert.Contains("checkpoint unadmitted coordinates", rejected.Error.Message);

            var head = history[^1].DagRun!.Checkpoint;
            using var fold = new DagRunHistoryVerifier(head.RunId, head.StreamVersion.Value, head.Sha256, false);
            foreach (var row in history.SelectMany(Rows))
                if (!fold.Add(row)) break;
            var report = fold.Complete(history.Count);
            Assert.Equal(DagVerificationStatus.UnverifiableHistory, report.Status);
            Assert.Equal(3, report.Version);
            Assert.Null(report.Plan);
        }

        [Fact]
        public void MatchingCheckpointCannotMaskDamagedHistoryOrMissingAnchors()
        {
            var committed = History("success");
            var head = committed[^1].DagRun!.Checkpoint;
            var rows = committed.SelectMany(Rows).ToArray();
            void Reject(IEnumerable<DagHistoryRow> input, long? version, string? digest = null,
                long? count = null, long? headVersion = null)
            {
                using var fold = new DagRunHistoryVerifier(head.RunId, headVersion ?? head.StreamVersion.Value,
                    digest ?? head.Sha256, false);
                foreach (var row in input)
                    if (!fold.Add(row)) break;
                var result = fold.Complete(count ?? committed.Count);
                Assert.Equal(DagVerificationStatus.UnverifiableHistory, result.Status);
                Assert.Equal(version, result.Version);
                Assert.Null(result.Plan);
                Assert.Equal(result, fold.Compare(head.Sha256, true, true));
                Assert.Throws<InvalidOperationException>(() => fold.CheckpointBytes);
            }

            Reject(rows.Skip(1), 1);
            Reject(rows.Where(r => r.Version != 2), 2);
            Reject([rows[0], .. rows], 1);
            Reject(rows[..^1], rows.Length);
            Reject([.. rows, rows[0] with { Version = rows.Length + 1 }], rows.Length + 1);
            Reject(rows, null, "");
            Reject(rows, rows.Length, new string('0', 64));
            Reject(rows, null, count: committed.Count + 1);
            Reject(rows, null, headVersion: 0);
            Reject(rows, null, headVersion: DagRunHistoryVerifier.MaximumEvents + 1);
            var second = rows[1];
            var fact = DagRunRecordCodecV1.Deserialize(second.Payload);
            DagHistoryRow Reencode(byte[] bytes) => second with
            {
                Payload = bytes, Checksum = Convert.ToHexStringLower(SHA256.HashData(bytes))
            };
            foreach (var damaged in new[]
                     {
                         second with { Format = 2 }, second with { Kind = "workflow-started" },
                         second with { OperationId = Guid.NewGuid() }, second with { Checksum = head.Sha256 },
                         second with { At = second.At.AddTicks(1) }, second with { Fingerprint = head.Sha256 },
                         second with { ResultVersion = 0 }, second with { ReceiptPayload = [] },
                         second with { ReceiptPayload = rows[2].ReceiptPayload },
                         Reencode([.. second.Payload, 32]),
                         Reencode(DagRunRecordCodecV1.Serialize(fact with { RunId = Guid.NewGuid() })),
                         Reencode(DagRunRecordCodecV1.Serialize(fact with { StreamVersion = new(3) })),
                         Reencode(DagRunRecordCodecV1.Serialize(fact with { OperationId = Guid.NewGuid() }))
                     })
                Reject([rows[0], damaged, .. rows.Skip(2)], 2);

            // Split the last two facts into separate operations with otherwise coherent bounds.
            // The reducer alone accepts the first, but append cannot commit an unclosed final join.
            var final = Snapshot(committed[^1]);
            var facts = committed[^1].DagRun!.Records;
            var unclosed = final with
            {
                StreamVersion = facts[0].StreamVersion, State = DagRunStateV1.Running, CompletedAt = null
            };
            var join = Batch(unclosed, [facts[0]], null, []);
            var end = Batch(final, [facts[1] with { OperationId = Guid.NewGuid() }], null, []);
            Reject([.. rows[..^2], .. Rows(join), .. Rows(end)], rows.Length - 1, count: committed.Count + 1);
            Reject([.. rows[..^1], rows[^1] with { ReceiptPayload = rows[0].ReceiptPayload }], rows.Length);
            Reject([.. rows[..^2], rows[^2] with { Fingerprint = head.Sha256 }, rows[^1]], rows.Length);
            var reused = Batch(Snapshot(committed[1]), [fact with { OperationId = rows[0].OperationId }], null,
                committed[1].OutboxRecords);
            Reject([rows[0], .. Rows(reused), .. rows.Skip(2)], 2);
        }

        [Fact]
        public void TruncatedProviderTimesAndRetainedIntentFingerprintsAreBoundIntoThePlan()
        {
            var committed = History("success");
            var head = committed[^1].DagRun!.Checkpoint;
            var rows = committed.SelectMany(Rows).ToArray();
            string Verify(DagHistoryRow[] input)
            {
                using var fold = new DagRunHistoryVerifier(head.RunId, head.StreamVersion.Value, head.Sha256, true);
                foreach (var row in input)
                    Assert.True(fold.Add(row with { At = row.At.AddTicks(-(row.At.Ticks % 10)) }));
                Assert.Equal(DagVerificationStatus.Verified, fold.Complete(committed.Count).Status);
                var report = fold.Compare(head.Sha256, false, false);
                Assert.Equal(DagVerificationStatus.ProjectionMismatch, report.Status);
                Assert.NotNull(report.Plan);
                Assert.NotEqual(report.Plan, fold.Compare(new string('a', 64), false, false).Plan);
                return report.Plan;
            }
            var plan = Verify(rows);
            Assert.Equal(plan, Verify(rows));
            var admitted = committed[1];
            var differentIntent = admitted.OutboxRecords[0] with { OutboxRecordId = OutboxRecordId.New() };
            var alternate = Batch(Snapshot(admitted), admitted.DagRun!.Records, null, [differentIntent]);
            rows[1] = Assert.Single(Rows(alternate));
            Assert.NotEqual(plan, Verify(rows));
        }

        private static async Task<ProviderCommitBatch> Commit(IWorkflowEventStore store, ProviderCommitBatch batch,
            CancellationToken token)
        {
            var append = batch.DagRun!;
            if (append.Records[0].Kind != DagRunRecordKindV1.Created)
            {
                var purpose = append.Records[0].Kind switch
                {
                    DagRunRecordKindV1.InputAdmitted or DagRunRecordKindV1.MappingFailed => DagRunLeasePurposeV1.Admission,
                    DagRunRecordKindV1.ChildJoined => DagRunLeasePurposeV1.ChildJoin,
                    DagRunRecordKindV1.CancellationRequested => DagRunLeasePurposeV1.RunCancellation,
                    _ => DagRunLeasePurposeV1.IntegrityReconciliation
                };
                var request = Request(append.Checkpoint.RunId) with { Purpose = purpose };
                var lease = await store.AcquireDagRunLeaseAsync(request, token);
                Assert.Equal(DagRunLeaseOutcomeV1.Granted, lease.Outcome);
                batch = batch with { DagRun = append with { Fence = lease.Fence } };
            }
            var result = await store.AppendAsync(batch, token);
            Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
            if (batch.DagRun!.Fence is { } fence)
                await store.ReleaseDagRunLeaseAsync(fence, token);
            return batch;
        }

        private static IEnumerable<DagHistoryRow> Rows(ProviderCommitBatch batch)
        {
            var append = batch.DagRun!;
            var admitted = append.Records.SelectMany(r => r.ChangedNodes).SingleOrDefault(n => n.InputWrite != null);
            var receipt = JsonSerializer.SerializeToUtf8Bytes(new
            {
                append.OperationId, append.OperationFingerprint, ResultVersion = append.Checkpoint.StreamVersion.Value,
                Outcome = "Committed", Ordinal = admitted?.Ordinal, ChildInstanceId = admitted?.ChildInstanceId?.Value,
                MappedInputFingerprint = admitted?.InputWrite?.Fingerprint
            }, Json);
            foreach (var record in append.Records)
            {
                var bytes = DagRunRecordCodecV1.Serialize(record);
                using var doc = JsonDocument.Parse(bytes);
                yield return new(record.StreamVersion.Value, record.OperationId,
                    doc.RootElement.GetProperty("kind").GetString()!, 1, bytes,
                    Convert.ToHexStringLower(SHA256.HashData(bytes)), record.UpdatedAt, append.OperationFingerprint,
                    append.Checkpoint.StreamVersion.Value, receipt);
            }
        }

        // Construct expected states and exact wire bytes independently of the fold.
        private static List<ProviderCommitBatch> History(string scenario)
        {
            var state = Initial();
            var graph = state.Graph;
            var children = graph.Nodes.ToArray();
            children[0] = children[0] with { OutputContractKey = "input" };
            children[1] = children[1] with { DirectDependencies = [0] };
            var nodes = state.Nodes.ToArray();
            nodes[1] = nodes[1] with { State = DagNodeStateV1.Pending, ReadyAt = null };
            if (scenario == "mapping")
            {
                children = [.. children, new(2, "independent", graph.Definition, "input", null, [])];
                nodes = [.. nodes, nodes[0] with { Ordinal = 2 }];
            }
            state = state with { Graph = graph with { Nodes = children }, Nodes = nodes };
            var history = new List<ProviderCommitBatch> { Creation(state) };

            void Start(int ordinal)
            {
                var batch = Admit(state, new(state.RunId, Guid.NewGuid(), 1, Guid.NewGuid()), ordinal);
                history.Add(batch);
                state = Snapshot(batch);
            }

            void Mutate(DagRunRecordKindV1 kind, DagRunStateV1 outcome, params DagRunNodeStateV1[] changed)
            {
                var time = state.UpdatedAt.AddTicks(1);
                var mutations = changed.Select(n => new DagRunNodeChangeV1(n.Ordinal, n.State, n.ChildInstanceId,
                    null, n.Output, n.FailureCode, n.ReadyAt, n.StartedAt, n.CompletedAt)).ToArray();
                var terminal = outcome is DagRunStateV1.Succeeded or DagRunStateV1.Failed or DagRunStateV1.Cancelled;
                var operation = Guid.NewGuid();
                var version = state.StreamVersion.Next();
                var facts = new List<DagRunRecordV1>
                {
                    new(1, kind, state.RunId, operation, version, terminal ? state.State : outcome, null,
                        mutations, time, null)
                };
                if (terminal)
                {
                    version = version.Next();
                    facts.Add(new(1, DagRunRecordKindV1.Terminal, state.RunId, operation, version, outcome, null,
                        [], time, time));
                }
                var after = state.Nodes.ToArray();
                foreach (var node in changed) after[node.Ordinal] = node;
                state = state with { StreamVersion = version, State = outcome, Nodes = after,
                    UpdatedAt = time, CompletedAt = terminal ? time : null };
                history.Add(Batch(state, facts, null, []));
            }

            DagRunNodeStateV1 End(int ordinal, DagNodeStateV1 outcome, string? code = null,
                DagRunValueV1? output = null) => state.Nodes[ordinal] with
            {
                State = outcome, CompletedAt = state.UpdatedAt.AddTicks(1), FailureCode = code, Output = output
            };

            if (scenario != "mapping") Start(0);
            switch (scenario)
            {
                case "success":
                    Mutate(DagRunRecordKindV1.ChildJoined, DagRunStateV1.Running,
                        End(0, DagNodeStateV1.Succeeded, output: Value()),
                        state.Nodes[1] with { State = DagNodeStateV1.Ready, ReadyAt = state.UpdatedAt.AddTicks(1) });
                    Start(1);
                    Mutate(DagRunRecordKindV1.ChildJoined, DagRunStateV1.Succeeded, End(1, DagNodeStateV1.Succeeded));
                    break;
                case "mapping":
                    Mutate(DagRunRecordKindV1.MappingFailed, DagRunStateV1.Running,
                        End(0, DagNodeStateV1.Failed, "DAG_INPUT_MAPPING_INVALID"),
                        End(1, DagNodeStateV1.DependencyBlocked, "DEPENDENCY_BLOCKED"));
                    Start(2);
                    Mutate(DagRunRecordKindV1.ChildJoined, DagRunStateV1.Failed, End(2, DagNodeStateV1.Succeeded));
                    break;
                case "child-failure" or "child-cancel":
                    Mutate(DagRunRecordKindV1.ChildJoined, DagRunStateV1.Failed,
                        End(0, DagNodeStateV1.Failed, scenario == "child-cancel" ? "CHILD_CANCELLED" : "CHILD_FAILED"),
                        End(1, DagNodeStateV1.DependencyBlocked, "DEPENDENCY_BLOCKED"));
                    break;
                case "cancellation":
                    Mutate(DagRunRecordKindV1.CancellationRequested, DagRunStateV1.CancellationRequested,
                        state.Nodes[0] with { State = DagNodeStateV1.CancellationRequested },
                        End(1, DagNodeStateV1.Cancelled));
                    Mutate(DagRunRecordKindV1.IntegrityFaulted, DagRunStateV1.IntegrityFault);
                    Mutate(DagRunRecordKindV1.PoisonReconciled, DagRunStateV1.CancellationRequested);
                    Mutate(DagRunRecordKindV1.ChildJoined, DagRunStateV1.Cancelled, End(0, DagNodeStateV1.Cancelled));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario));
            }
            return history;
        }
    }
}
