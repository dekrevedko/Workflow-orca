using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ProviderNativeFaultFrameAssertions
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static JsonElement[] Rows(SortedDictionary<string, string[]> frame, string component) =>
        frame[component].Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();

    private static JsonElement Payload(JsonElement row) =>
        JsonSerializer.Deserialize<JsonElement>(row.GetProperty("payload_json").GetString()!);

    private static JsonElement[] AddedRecords(SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after)
    {
        const string records = "orcacore_workflow_records";
        return after[records].Except(before[records], StringComparer.Ordinal).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
    }

    public static void Positive(string domain, ProviderNativeFaultCertification.Transition transition,
        SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after, bool sqlServer)
    {
        var changes = domain switch
        {
            "workflow" when sqlServer => new Dictionary<string, int>
            {
                ["orcacore_stream_heads"] = 1, ["orcacore_stream_events"] = 3,
                ["orcacore_workflow_records"] = 8
            },
            "workflow" => new Dictionary<string, int>
            {
                ["orcacore_stream_heads"] = 1, ["orcacore_events"] = 3, ["orcacore_checkpoints"] = 1,
                ["orcacore_inbox"] = 1, ["orcacore_inbox_routes"] = 1, ["orcacore_start_idempotency"] = 1,
                ["orcacore_outbox"] = 1, ["orcacore_instance_projections"] = 1,
                ["orcacore_active_wait_projections"] = 1, ["orcacore_timers"] = 1
            },
            "dag" => new Dictionary<string, int>
            {
                ["dag_runs"] = 0, ["dag_run_events"] = 1, ["dag_run_nodes"] = 0,
                ["dag_run_operations"] = 1, ["dag_run_lease_requests"] = 0,
                [sqlServer ? "orcacore_workflow_records" : "orcacore_outbox"] = 2
            },
            "governance" when sqlServer => new Dictionary<string, int> { ["doc:resource-governance:streams"] = 0 },
            "governance" => new Dictionary<string, int>
                { ["orcacore_resource_governance_streams"] = 0, ["orcacore_resource_governance_records"] = 2 },
            _ => throw new ArgumentException("Unknown domain", nameof(domain))
        };
        if (domain == "workflow") changes.Add("orcacore_instance_authority", 1);
        if (domain == "governance") changes.Add("orcacore_instance_authority", 0);
        Assert.Equal(before.Keys, after.Keys);
        foreach (var component in before.Keys)
        {
            if (sqlServer && domain == "governance" && component == "orcacore_provider_state")
            {
                var original = Assert.Single(Rows(before, component));
                var changed = Assert.Single(Rows(after, component));
                Assert.Equal("resource-governance", changed.GetProperty("state_key").GetString());
                Assert.Equal(original.GetProperty("state_revision").GetInt64() + 1, changed.GetProperty("state_revision").GetInt64());
                continue;
            }
            if (sqlServer && domain == "workflow" && component == "orcacore_acceptance")
            {
                var previous = Assert.Single(Rows(before, component)).GetProperty("high_water").GetInt64();
                var current = Assert.Single(Rows(after, component)).GetProperty("high_water").GetInt64();
                Assert.Equal(previous + 1, current);
                var inserted = Assert.Single(AddedRecords(before, after), row => row.GetProperty("family").GetString() == "inbox");
                Assert.Equal(current, inserted.GetProperty("acceptance").GetInt64());
                Assert.Equal(current, Payload(inserted).GetProperty("acceptanceSequence").GetInt64());
                continue;
            }
            if (sqlServer && domain != "governance" && component == "orcacore_worker_turn")
            {
                var previous = Assert.Single(Rows(before, component)).GetProperty("high_water").GetInt64();
                var current = Assert.Single(Rows(after, component)).GetProperty("high_water").GetInt64();
                Assert.Equal(previous + (domain == "dag" ? 2 : 1), current);
                continue;
            }
            if (changes.TryGetValue(component, out var delta))
            {
                Assert.True(after[component].Length == before[component].Length + delta, "Positive component count: " + component);
                if (domain == "workflow" || delta > 0)
                    foreach (var old in before[component]) Assert.Contains(old, after[component]);
            }
            else Assert.True(before[component].SequenceEqual(after[component], StringComparer.Ordinal), "Unrelated component changed: " + component);
        }
        if (domain is "governance" or "workflow")
        {
            // The synthetic workload has one unbound canary. A new workflow
            // seeds its own epoch-zero row. The guarded governance write can
            // advance only the canary's provider-time floor.
            var id = (domain == "workflow" ? transition.Batch! : transition.Canary).StreamId.InstanceId.Value;
            var row = Rows(after, "orcacore_instance_authority").Single(r => r.GetProperty("instance_id").GetGuid() == id);
            var store = Assert.Single(Rows(after, "orcacore_execution_store")).GetProperty("incarnation").GetGuid();
            var metadata = InstanceAuthorityJson.Default.InstanceAuthority;
            var actual = JsonSerializer.Deserialize(row.GetProperty("payload").GetString()!, metadata)!;
            Assert.Equal(JsonValueKind.Null, row.GetProperty("recover_at").ValueKind);
            var expected = new InstanceAuthority { Instance = id, Store = store };
            if (domain == "governance")
            {
                var canary = Assert.Single(Rows(before, "orcacore_instance_authority"));
                Assert.Equal(id, canary.GetProperty("instance_id").GetGuid());
                expected = JsonSerializer.Deserialize(canary.GetProperty("payload").GetString()!, metadata)!;
                Assert.True(actual.Floor >= expected.Floor);
                expected.Floor = actual.Floor;
            }
            Assert.Equal(JsonSerializer.Serialize(expected, metadata), JsonSerializer.Serialize(actual, metadata));
        }
        if (domain == "governance") return; // Exact cold history, checksum, head and workflow canary checked through ports.
        var batch = transition.Batch!;
        var added = sqlServer ? AddedRecords(before, after) : [];
        if (sqlServer)
        {
            var families = domain == "dag" ? new[] { "outbox", "outbox" }
                : ["checkpoint", "inbox", "outbox", "projection", "route", "start", "summary", "timer"];
            Assert.Equal(families, added.Select(row => row.GetProperty("family").GetString()).Order(StringComparer.Ordinal));
            foreach (var item in added)
            {
                var text = item.GetProperty("key_text").GetString()!;
                Assert.Equal(SHA256.HashData(Encoding.Unicode.GetBytes(text)), item.GetProperty("key_digest").GetBytesFromBase64());
                if (domain == "workflow") Assert.Equal(batch.StreamId.InstanceId.Value, item.GetProperty("instance_id").GetGuid());
                if (item.GetProperty("family").GetString() != "outbox") continue;
                var saved = Payload(item);
                var persisted = Outbox(saved, true);
                Assert.Equal(persisted.OutboxRecordId.Value, item.GetProperty("record_id").GetGuid());
                Assert.Equal(persisted.DispatchAttempt, item.GetProperty("attempt").GetInt32());
                Assert.Equal(persisted.Generation, item.GetProperty("generation").GetInt64());
                Assert.Equal(persisted.Kind, item.GetProperty("lane").GetString());
                Assert.Equal(persisted.RecipientHostId, NullableGuid(item, "recipient_id"));
                Assert.Equal(persisted.DagRunSubscriptionId, NullableGuid(item, "subscription_id"));
                Assert.Equal(saved.GetProperty("workerTurn").GetInt64(), item.GetProperty("worker_turn").GetInt64());
            }
        }
        JsonElement[] Payloads(string family) => added.Where(r => r.GetProperty("family").GetString() == family).Select(Payload).ToArray();
        var outbox = sqlServer ? Payloads("outbox") : Rows(after, "orcacore_outbox");
        foreach (var expected in batch.OutboxRecords)
        {
            var row = outbox.Single(r => Outbox(r, sqlServer).OutboxRecordId == expected.OutboxRecordId);
            Outbox(row, sqlServer).Should().BeEquivalentTo(expected);
            AssertPending(row, sqlServer);
        }
        if (domain == "workflow")
        {
            var timer = batch.TimerSchedules.Single();
            var row = (sqlServer ? Payloads("timer") : Rows(after, "orcacore_timers")).Single(r =>
                sqlServer ? r.GetProperty("request").GetProperty("timerId").GetString() == timer.TimerId.ToString()
                : r.GetProperty("timer_id").GetString() == timer.TimerId.ToString());
            if (sqlServer)
            {
                row.GetProperty("request").Deserialize<TimerScheduleRequest>(Web).Should().BeEquivalentTo(timer);
                Assert.Equal(JsonValueKind.Null, row.GetProperty("claimedUntil").ValueKind);
                var route = Payloads("route").Single(r => r.GetProperty("route").GetProperty("instanceId").GetString() == batch.StreamId.InstanceId.ToString());
                Assert.Equal(1, route.GetProperty("revision").GetInt64());
                route.GetProperty("route").Deserialize<InboxRouteKey>(Web).Should().BeEquivalentTo(batch.InboxRouteMutations.Single().Route);
            }
            else
            {
                Assert.Equal(timer.InstanceId.ToString(), row.GetProperty("instance_id").GetString());
                Assert.Equal(timer.CommandId.ToString(), row.GetProperty("command_id").GetString());
                Assert.Equal(timer.FireAt, row.GetProperty("fire_at").GetDateTimeOffset());
                Assert.Equal(timer.WakeupName, row.GetProperty("wakeup_name").GetString());
                Assert.False(row.GetProperty("claimed").GetBoolean());
                Assert.Equal(JsonValueKind.Null, row.GetProperty("claimed_until").ValueKind);
                var routes = Rows(after, "orcacore_inbox_routes").ExceptBy(Rows(before, "orcacore_inbox_routes").Select(r => r.GetRawText()), r => r.GetRawText()).ToArray();
                var route = Assert.Single(routes);
                Assert.Equal(1, route.GetProperty("revision").GetInt64());
                var submitted = batch.InboxRouteMutations.Single().Route;
                var routeKey = $"direct|{submitted.InstanceId!.Value:D}|{submitted.EventContractVersion.Value}|" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(submitted.EventName.Value)) + "|" +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(submitted.CorrelationId.Value));
                Assert.Equal(routeKey, route.GetProperty("route_key").GetString());
            }
            return;
        }
        var dag = batch.DagRun!;
        var operation = Rows(after, "dag_run_operations").Single(r => r.GetProperty("operation_id").GetGuid() == dag.OperationId);
        Assert.Equal(dag.OperationFingerprint, operation.GetProperty("operation_fingerprint").GetString());
        Assert.Equal(2, operation.GetProperty("result_version").GetInt64());
        var receipt = JsonSerializer.Deserialize<JsonElement>(operation.GetProperty("receipt_payload").GetBytesFromBase64());
        Assert.Equal(dag.OperationId, receipt.GetProperty("operationId").GetGuid());
        Assert.Equal(dag.OperationFingerprint, receipt.GetProperty("operationFingerprint").GetString());
        Assert.Equal("Committed", receipt.GetProperty("outcome").GetString());
        Assert.True(receipt.GetProperty("resultVersion").GetInt64() == 2, "DAG operation receipt resultVersion differs.");
        var node = Assert.Single(Rows(after, "dag_run_nodes"));
        var expectedNode = JsonSerializer.Deserialize<JsonElement>(dag.Checkpoint.Payload).GetProperty("snapshot").GetProperty("nodes")[0];
        Assert.Equal(expectedNode.GetProperty("state").GetString(), node.GetProperty("state").GetString());
        Assert.Equal(expectedNode.GetProperty("ordinal").GetInt32(), node.GetProperty("ordinal").GetInt32());
        Assert.Equal(expectedNode.GetProperty("childInstanceId").GetGuid(), node.GetProperty("child_id").GetGuid());
        var input = expectedNode.GetProperty("input");
        Assert.True(node.GetProperty("input_present").GetBoolean());
        Assert.Equal(input.GetProperty("bytes").GetBytesFromBase64(), node.GetProperty("input_bytes").GetBytesFromBase64());
        Assert.Equal(input.GetProperty("fingerprint").GetString(), node.GetProperty("input_fingerprint").GetString());
        Assert.Equal(input.GetProperty("contractKey").GetString(), node.GetProperty("input_contract").GetString());
        Assert.Equal(input.GetProperty("codecFormat").GetString(), node.GetProperty("input_codec").GetString());
        Assert.Equal(node.GetProperty("child_id").GetGuid(), receipt.GetProperty("childInstanceId").GetGuid());
        Assert.Equal(node.GetProperty("ordinal").GetInt32(), receipt.GetProperty("ordinal").GetInt32());
        Assert.Equal(node.GetProperty("input_fingerprint").GetString(), receipt.GetProperty("mappedInputFingerprint").GetString());
        var head = Assert.Single(Rows(after, "dag_runs"));
        Assert.Equal(dag.Checkpoint.Payload, head.GetProperty("checkpoint_payload").GetBytesFromBase64());
        Assert.Equal(dag.Checkpoint.Sha256, head.GetProperty("checkpoint_sha256").GetString());
        Assert.Equal(dag.Fence!.OwnerId, head.GetProperty("owner_id").GetGuid());
        Assert.Equal(dag.Fence.Token, head.GetProperty("owner_fence").GetInt64());
        Assert.Equal(dag.Fence.RequestId, head.GetProperty("lease_request_id").GetGuid());
        var request = Assert.Single(Rows(after, "dag_run_lease_requests"));
        Assert.True(request.GetProperty("append_committed").GetBoolean());
        Assert.Equal(dag.Fence.RequestId, request.GetProperty("request_id").GetGuid());
        var sub = transition.Subscription!;
        var notice = outbox.Single(r => Outbox(r, sqlServer).DagRunSubscriptionId == sub.SubscriptionId);
        var write = Outbox(notice, sqlServer);
        Assert.Equal(sub.RunId, write.DagRunOwner);
        Assert.Equal(sub.RecipientHostId, write.RecipientHostId);
        Assert.Equal("dag-run-ready-v1", write.Kind);
        var key = $"dag-notice-v1\n{sub.RunId:D}\n2\n{sub.SubscriptionId:D}\n";
        Assert.Equal(Guid.ParseExact(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32], "N"), write.OutboxRecordId.Value);
        var payload = JsonSerializer.Deserialize<JsonElement>(write.Payload);
        Assert.Equal(sub.RunId, payload.GetProperty("runId").GetGuid());
        Assert.Equal(sub.SubscriptionId, payload.GetProperty("subscriptionId").GetGuid());
        Assert.Equal(2, payload.GetProperty("version").GetInt64());
        Assert.Equal(3, payload.EnumerateObject().Count());
        AssertPending(notice, sqlServer);
    }

    internal static OutboxWrite Outbox(JsonElement row, bool sqlServer) => sqlServer
        ? row.GetProperty("write").Deserialize<OutboxWrite>(Web)!
        : new(new(row.GetProperty("outbox_record_id").GetGuid()), row.GetProperty("kind").GetString()!, row.GetProperty("payload").GetBytesFromBase64())
        {
            DagRunOwner = NullableGuid(row, "dag_run_owner"), RecipientHostId = NullableGuid(row, "recipient_host_id"),
            DagRunSubscriptionId = NullableGuid(row, "dag_run_subscription_id"), DispatchAttempt = row.GetProperty("dispatch_attempt").GetInt32()
        };
    private static Guid? NullableGuid(JsonElement row, string field) => row.GetProperty(field).ValueKind == JsonValueKind.Null ? null : row.GetProperty(field).GetGuid();
    internal static void AssertPending(JsonElement row, bool sqlServer)
    {
        if (sqlServer) Assert.Equal(0, row.GetProperty("state").GetInt32());
        else Assert.Equal("Pending", row.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty(sqlServer ? "claimedUntil" : "claimed_until").ValueKind);
    }

    public static async Task CommittedControlAsync(string component, Func<Task<SortedDictionary<string, string[]>>> read,
        Func<Task> corrupt, Func<Task> restore, Func<Task> positiveOracle, Action<string> record, bool sqlServer, string positiveMember)
    {
        var original = await read();
        try
        {
            await corrupt(); // A committed fixture write; the cold reader cannot see an uncommitted test transaction.
            var altered = await read();
            var changed = original.Keys.Where(k => !original[k].SequenceEqual(altered[k], StringComparer.Ordinal)).ToArray();
            Assert.Equal(sqlServer && component.StartsWith("doc:", StringComparison.Ordinal)
                ? new[] { component, "orcacore_provider_state" }.Order(StringComparer.Ordinal) : [component], changed);
            var rejection = Assert.Throws<Xunit.Sdk.TrueException>(() => ProviderNativeFaultCertification.EqualFrame(original, altered));
            Assert.Contains("Committed component changed: " + component, rejection.Message, StringComparison.Ordinal);
            var positiveFailure = Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(await Record.ExceptionAsync(positiveOracle));
            Assert.Contains(positiveMember, positiveFailure.Message, StringComparison.Ordinal);
            record($"COMMITTED_CONTROL={component}; original={ProviderNativeFaultCertification.Digest(original)}; altered={ProviderNativeFaultCertification.Digest(altered)}; named={rejection.Message.Split('\n')[0]}; positive={positiveFailure.GetType().Name}; positiveMember={positiveMember}");
        }
        finally { await restore(); }
        ProviderNativeFaultCertification.EqualFrame(original, await read());
        await positiveOracle();
    }
}
