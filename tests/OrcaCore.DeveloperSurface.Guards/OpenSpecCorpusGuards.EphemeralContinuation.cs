using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string ContinuationChange = "repair-ephemeral-continuation-commit-boundaries";
    private const string ContinuationAmendment = "openspec/changes/" + ContinuationChange + "/artifacts/amendment.json";
    private const string ContinuationAmendmentHash = "d16ea6a39231e5235b364c0bcb0140526630bbc1de5f1169781dfc769bbdec33";
    private const string ContinuationState = "openspec/changes/" + ContinuationChange + "/artifacts/execution-state.json";

    private static JsonElement ReadContinuationAmendment(string root)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, ContinuationAmendment)));
        Sha256(text).Should().Be(ContinuationAmendmentHash);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    internal static string BeforeContinuationAmendment(string root, string path, string current)
    {
        if (path is not ("docs/specs/17-selected-mode-capability-matrix.md" or "docs/specs/12-acceptance-criteria.md")) return current;
        current = BeforeSqlContinuationIntegration(root, path, current, true);
        var edit = ReadContinuationAmendment(root).GetProperty("edits").EnumerateArray()
            .Single(row => row.GetProperty("path").GetString() == path);
        var beforeHash = edit.GetProperty("beforeSha256").GetString();
        // Historical projection chains may already hold the checked predecessor.
        // The current-state guard below separately requires the exact successor.
        if (Sha256(current) == beforeHash) return current;
        Sha256(current).Should().Be(edit.GetProperty("afterSha256").GetString());
        var append = edit.GetProperty("append").GetString()!;
        current.EndsWith(append, StringComparison.Ordinal).Should().BeTrue();
        current = current[..^append.Length];
        foreach (var replacement in edit.GetProperty("replacements").EnumerateArray().Reverse())
        {
            var after = replacement.GetProperty("after").GetString()!;
            current.Split(after, StringSplitOptions.None).Should().HaveCount(2);
            current = current.Replace(after, replacement.GetProperty("before").GetString()!, StringComparison.Ordinal);
        }
        Sha256(current).Should().Be(beforeHash, "only the separately approved E06 edits may precede older history checks");
        return current;
    }

    internal static void ProjectContinuationRegistry(JsonObject current)
    {
        if (current["ephemeralContinuationOwnership"] is not { } pointer) return;
        var expected = JsonNode.Parse("""
            { "change": "repair-ephemeral-continuation-commit-boundaries",
              "amendment": "openspec/changes/repair-ephemeral-continuation-commit-boundaries/artifacts/amendment.json",
              "amendmentSha256": "d16ea6a39231e5235b364c0bcb0140526630bbc1de5f1169781dfc769bbdec33",
              "designVerdict": "verification/tla/ephemeral-coverage/E06-astra-design-review.md",
              "designVerdictSha256": "c73de8a7face7d6b6a6752229c1132888b897b12d6524adbc327695f8866fd9e",
              "stage": "CanonicalSynced",
              "executionState": "openspec/changes/repair-ephemeral-continuation-commit-boundaries/artifacts/execution-state.json",
              "requirementCount": 4 }
            """);
        JsonNode.DeepEquals(pointer, expected).Should().BeTrue("the E06 registry extension is exact and separately reviewed");
        current.Remove("ephemeralContinuationOwnership");
    }

    [Fact]
    public void EphemeralContinuationAmendment_PreservesReviewedHistoryAndExactExecutionStages()
        => ValidateContinuationAmendment(FixtureDefinitions.RepositoryRoot());

    // The four event changes followed the reviewed continuation and state-query
    // APIs. Undo only their pinned edits, in descending line order, before replaying
    // the older approvals. Verify both complete snapshots for every assembly.
    private sealed record ApiLineEdit(int Line, int Remove, string[] Previous);
    private sealed record EventApiAmendment(string Current, string Original, ApiLineEdit[] Edits);
    private static readonly Lazy<Dictionary<string, EventApiAmendment>> EventApiAmendments = new(() =>
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(FixtureDefinitions.RepositoryRoot(),
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/event-contract-api-amendments.json")));
        Sha256(text).Should().Be("8ba17c183e4e7c440e700ed9f0eeeed182add36bce5e591aee84d613eee7518a");
        return JsonSerializer.Deserialize<Dictionary<string, EventApiAmendment>>(text)!;
    });

    // Restore the reviewed event-era input before traversing the older approvals.
    // Both captured metadata and the live baseline must match the new complete file.
    private static readonly Lazy<Dictionary<string, EventApiAmendment>> ProtectedApiAmendments = new(() =>
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(FixtureDefinitions.RepositoryRoot(),
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/protected-execution-api-amendments.json")));
        Sha256(text).Should().Be("f8c9fdbe016395ba7187e982357f2a9ab6a1105d3ba45917ddcbdc3d5ceaa4a1");
        return JsonSerializer.Deserialize<Dictionary<string, EventApiAmendment>>(text)!;
    });

    private static readonly Lazy<Dictionary<string, EventApiAmendment>> ExecutionResourceApiAmendments = new(() =>
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(FixtureDefinitions.RepositoryRoot(),
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/execution-resource-api-amendments.json")));
        Sha256(text).Should().Be("62aea60f4de239f4347750037430fce4d2a6c1db2c3ab3f9c495bccb08fccf47");
        return JsonSerializer.Deserialize<Dictionary<string, EventApiAmendment>>(text)!;
    });

    private static string BeforeEventContractApi(string assembly, string current)
    {
        if (ExecutionResourceApiAmendments.Value.TryGetValue(assembly, out var resources))
            current = RestoreApiPredecessor(assembly, current, resources);
        // Remove only the inherited Durable terminal wait before verifying earlier API checkpoints.
        if (assembly == "OrcaCore")
            current = RestoreApiPredecessor(assembly, current, new EventApiAmendment(
                "d7a3d0f1c3ff516723ceb3d31bf2dea794c47a5cad3e6ef678468b3e780c5a23",
                "47068afb981f01085c4ac1df6330b070d57e5524b20b17559fb1884409e1e6b2",
                [new ApiLineEdit(1533, 1, [])]));
        // Restore the exact predecessor of the operating policy declarations before checking earlier snapshots.
        if (assembly == "OrcaCore.Durable.Hosting")
            current = RestoreApiPredecessor(assembly, current, new EventApiAmendment(
                "ed2d82e5cbebad611312fdb998b5ef0d29e239d06b1a48b3850938923218500e",
                "fabce4b65ba432d282648604346123365d4c5e2abc523199d22f7c14faa8fc16",
                [new ApiLineEdit(20, 20, []), new ApiLineEdit(12, 1, [])]));
        // Restore the exact predecessor of the grouping declarations before checking earlier snapshots.
        if (assembly == "OrcaCore.Durable.Hosting")
            current = RestoreApiPredecessor(assembly, current, new EventApiAmendment(
                "fabce4b65ba432d282648604346123365d4c5e2abc523199d22f7c14faa8fc16",
                "73d9bdf124bd5bd9c7f7111123f4bde6ffc992722a0355d7ba2b89b9786d6e4c",
                [new ApiLineEdit(14, 4, [])]));
        if (ProtectedApiAmendments.Value.TryGetValue(assembly, out var lifecycle))
            current = RestoreApiPredecessor(assembly, current, lifecycle);
        return RestoreApiPredecessor(assembly, current, EventApiAmendments.Value[assembly]);
    }

    private static string RestoreApiPredecessor(string assembly, string current, EventApiAmendment amendment)
    {
        Sha256(current).Should().Be(amendment.Current, $"the current {assembly} API is pinned");
        var lines = current.Split('\n').ToList();
        foreach (var edit in amendment.Edits)
        {
            lines.RemoveRange(edit.Line - 1, edit.Remove);
            lines.InsertRange(edit.Line - 1, edit.Previous);
        }
        var original = string.Join('\n', lines);
        Sha256(original).Should().Be(amendment.Original, $"the predecessor {assembly} API is pinned");
        return original;
    }

    internal static string BeforeContinuationApi(string current)
    {
        current = BeforeDurableStateQueryApi(BeforeEventContractApi("OrcaCore", current));
        const string oldBlock = "  property [OrcaCore]OrcaCore.EventId! EventId { get:public }\n  property [OrcaCore]OrcaCore.WorkflowEventContract! EventContract { get:public }";
        const string newBlock = "  property [OrcaCore]OrcaCore.EventId! EventId { get:public }\n  property [OrcaCore]OrcaCore.EventId? CausationEventId { get:public } attributes [[System.Private.CoreLib]System.Runtime.CompilerServices.NullableAttribute(2)]\n  property [OrcaCore]OrcaCore.WorkflowEventContract! EventContract { get:public }";
        if (!current.Contains(newBlock, StringComparison.Ordinal)) return current;
        Sha256(current).Should().Be("6163324bef696547da680a5128ffa96ca7c65e7f32050a155b21b2f594a48fb1");
        var start = current.IndexOf("type public sealed class OrcaCore.EventEnvelope", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var end = current.IndexOf("\ntype ", start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        var envelope = current[start..end];
        envelope.Split(newBlock, StringSplitOptions.None).Should().HaveCount(2);
        var prior = current[..start] + envelope.Replace(newBlock, oldBlock, StringComparison.Ordinal) + current[end..];
        Sha256(prior).Should().Be("b162c650b7dfae35561ab3de3bb437e2e2eb0fcbe3a6c021e6565dfeceab1cd6");
        return prior;
    }

    private static void CaptureProvenanceCandidate(string root, string record)
    {
        var requested = Environment.GetEnvironmentVariable("ORCACORE_OPENSPEC_PROVENANCE_CANDIDATE");
        if (string.IsNullOrWhiteSpace(requested)) return;
        var path = Path.GetFullPath(requested);
        var approved = Path.GetFullPath(Path.Combine(root, "tests/OrcaCore.DeveloperSurface.Guards/Fixtures"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (path.StartsWith(approved, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Provenance capture cannot overwrite approved fixtures.");
        if (File.Exists(path)) throw new InvalidOperationException("Provenance candidate must be a fresh file.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, record, new UTF8Encoding(false));
        throw new InvalidOperationException($"Captured unapproved OpenSpec provenance in '{path}'. Review the exact diff before refreezing.");
    }

    private static void ValidateContinuationAmendment(string root)
    {
        var amendment = ReadContinuationAmendment(root);
        amendment.GetProperty("requirementCount").GetInt32().Should().Be(4);
        var registry = JsonNode.Parse(File.ReadAllText(Path.Combine(root,
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/post-gate-amendment-path.json")))!.AsObject();
        registry.ContainsKey("ephemeralContinuationOwnership").Should().BeTrue();
        ProjectContinuationRegistry(registry);
        (string Path, string Hash)[] verdicts =
        [
            ("E06-astra-design-review.md", "c73de8a7face7d6b6a6752229c1132888b897b12d6524adbc327695f8866fd9e"),
            ("E06-astra-delay-cancellation-supplement-review.md", "88dddee70e3fe34741d8f46bbe6248d0940a6837f1643e8cdd581e3ff3fc93c8"),
            ("E06-astra-host-gate-supplement-review.md", "c55d79c10668a90e235605637d57b667310d40792f1ce8d1539a7c4303f5b8bc"),
            ("E06-astra-timeout-outcome-supplement-review.md", "7132c6fd27a1bcb1f2c88cb51fb7098fa197773979d121426aabb964f079c782")
        ];
        foreach (var verdict in verdicts)
        {
            var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "verification/tla/ephemeral-coverage", verdict.Path)));
            Sha256(text).Should().Be(verdict.Hash);
            text.Should().Contain("APPROVE").And.Contain("Astra 6.2");
        }
        var design = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "verification/tla/ephemeral-coverage/E06-wait-timer-test-design.md")));
        Sha256(design).Should().Be("f76a7001e1d4d18e4d78b4bde786d7f4e78a784df36ae8656949c5f384ca8bd9");
        foreach (var edit in amendment.GetProperty("edits").EnumerateArray())
        {
            var path = edit.GetProperty("path").GetString()!;
            var current = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
            current = BeforeR07ReplayOwnerSynchronization(root, path, current);
            current = BeforeSqlContinuationIntegration(root, path, current, true);
            Sha256(current).Should().Be(edit.GetProperty("afterSha256").GetString());
            BeforeContinuationAmendment(root, path, current).Should().Be(DagFacadeApprovedHistory.TextAt(root,
                amendment.GetProperty("entryCommit").GetString()!, path));
        }
        var deltaPath = "openspec/changes/" + ContinuationChange + "/specs/ephemeral-continuation-ownership/spec.md";
        var delta = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, deltaPath)));
        delta.Should().Be(DagFacadeApprovedHistory.TextAt(root, "efc2694ceb93e2bf2a9fe56c544301a1ac9a9142", deltaPath));
        var canonical = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, "openspec/specs/ephemeral-continuation-ownership/spec.md")));
        canonical.Should().Be(DagFacadeApprovedHistory.TextAt(root, "efc2694ceb93e2bf2a9fe56c544301a1ac9a9142",
            "openspec/specs/ephemeral-continuation-ownership/spec.md"));
        var approved = PublicApiBaseline.ReadApproved();
        var captured = PublicApiBaseline.CaptureCurrent();
        foreach (var assembly in EventApiAmendments.Value.Keys)
        {
            var predecessor = DagFacadeApprovedHistory.TextAt(root, "065cf1f4f0a59ade0851dccff13f4b2a289a7a42",
                $"tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/{assembly}.api.txt");
            BeforeEventContractApi(assembly, approved[assembly]).Should().Be(predecessor);
            BeforeEventContractApi(assembly, captured[assembly]).Should().Be(predecessor);
        }
        var continuationApi = BeforeDurableStateQueryApi(BeforeEventContractApi("OrcaCore", approved["OrcaCore"]));
        Sha256(continuationApi).Should().Be("6163324bef696547da680a5128ffa96ca7c65e7f32050a155b21b2f594a48fb1");
        BeforeContinuationApi(approved["OrcaCore"]).Should().NotBe(continuationApi);
        canonical[canonical.IndexOf("### Requirement:", StringComparison.Ordinal)..].Should()
            .Be(delta[delta.IndexOf("### Requirement:", StringComparison.Ordinal)..]);
        Regex.Matches(canonical, "(?m)^### Requirement:").Count.Should().Be(4);

        using var execution = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, ContinuationState)));
        var state = execution.RootElement;
        state.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        state.GetProperty("designSha256").GetString().Should().Be(Sha256(design));
        var stages = state.GetProperty("stages").EnumerateArray().ToArray();
        stages.Select(stage => stage.GetProperty("name").GetString()).Should().Equal(
            "amendment-approval", "canonical-open-spec", "numbered-requirements", "acceptance-criteria",
            "implementation-tasks", "executable-evidence", "refreeze", "independent-approval");
        var plannedStages = amendment.GetProperty("stages").EnumerateArray().ToArray();
        var tasks = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "openspec/changes/" + ContinuationChange + "/tasks.md")));
        var reviewedTasks = DagFacadeApprovedHistory.TextAt(root, "efc2694ceb93e2bf2a9fe56c544301a1ac9a9142",
            "openspec/changes/" + ContinuationChange + "/tasks.md");
        Regex.Replace(tasks, @"(?m)^- \[[ x]\]", "- [ ]").Should().Be(
            Regex.Replace(reviewedTasks, @"(?m)^- \[[ x]\]", "- [ ]"),
            "only progress checkboxes may change in the reviewed task inventory");
        for (var i = 0; i < stages.Length; i++)
        {
            stages[i].GetProperty("task").GetString().Should().Be(plannedStages[i].GetProperty("task").GetString());
            var task = Regex.Escape(stages[i].GetProperty("task").GetString()!);
            var match = Regex.Match(tasks, @"(?m)^- \[([ x])\] " + task + " ");
            match.Success.Should().BeTrue();
            stages[i].GetProperty("state").GetString().Should().Be(match.Groups[1].Value == "x" ? "Complete" : "Open");
        }
        var phase = state.GetProperty("phase").GetString();
        phase.Should().BeOneOf("Implementation", "Complete");
        (phase == "Complete").Should().Be(Regex.IsMatch(tasks, @"(?m)^- \[x\] 3\.4 "));
        state.GetProperty("finalReview").GetString().Should().Be("verification/tla/ephemeral-coverage/E06-astra-review.md");
        if (phase != "Complete") state.GetProperty("finalReviewSha256").ValueKind.Should().Be(JsonValueKind.Null);
        if (phase == "Complete")
        {
            stages.Should().OnlyContain(stage => stage.GetProperty("state").GetString() == "Complete");
            Regex.Matches(tasks, @"(?m)^- \[ \]").Count.Should().Be(0);
            var reviewPath = state.GetProperty("finalReview").GetString();
            reviewPath.Should().Be("verification/tla/ephemeral-coverage/E06-astra-review.md");
            var verdict = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath!)));
            Sha256(verdict).Should().Be(state.GetProperty("finalReviewSha256").GetString());
            verdict.Should().Contain("APPROVE").And.Contain("E06");
        }
    }
}
