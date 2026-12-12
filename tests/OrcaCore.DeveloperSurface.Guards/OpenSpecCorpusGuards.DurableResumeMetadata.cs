using System.Text.Json;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string MetadataChange = "repair-durable-resume-metadata";
    private const string MetadataAmendment = "openspec/changes/" + MetadataChange + "/artifacts/amendment.json";
    private const string MetadataAmendmentSha256 = "3fcfe3643b0ee3289684d856fc31d18695f18eafb996b139cdcba95c5093840d";

    private static JsonElement ReadMetadataAmendment(string root)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, MetadataAmendment)));
        Sha256(text).Should().Be(MetadataAmendmentSha256);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    internal static string BeforeDurableMetadata(string root, string path, string current)
    {
        current = BeforeDagObserverSynchronization(root, path, current);
        current = BeforeD07Traceability(root, path, BeforeD07PrereleaseNotes(root, path, current));
        var row = ReadMetadataAmendment(root).GetProperty("edits").EnumerateArray()
            .SingleOrDefault(edit => edit.GetProperty("path").GetString() == path);
        if (row.ValueKind == JsonValueKind.Undefined) return current;
        if (Sha256(current) == row.GetProperty("beforeSha256").GetString()) return current;
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, "f31435adca42d46e9aa6ac12f2d23145ae856fac", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        var after = prior;
        foreach (var edit in row.GetProperty("replacements").EnumerateArray())
        {
            var before = edit.GetProperty("before").GetString()!;
            after.Split(before, StringSplitOptions.None).Should().HaveCount(2);
            after = after.Replace(before, edit.GetProperty("after").GetString()!, StringComparison.Ordinal);
        }
        after += row.GetProperty("append").GetString();
        after.Should().Be(current, "only the approved D01 document operation set may be projected");
        return prior;
    }

    private static void ValidateDurableMetadataAmendment(string root)
    {
        ValidateD07Traceability(root);
        ValidateD07PrereleaseNotes(root);
        var amendment = ReadMetadataAmendment(root);
        const string reviewPath = "verification/tla/durable-coverage/D01-astra-design-review.md";
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath)));
        Sha256(review).Should().Be("6561d106907917e8ebd98cdc91544f1ecccd60027ea0c5af20b4732abcf4faf9");
        review.Should().Contain("APPROVE G1 and G2").And.Contain("same-authoring-session");
        foreach (var row in amendment.GetProperty("edits").EnumerateArray())
        {
            var path = row.GetProperty("path").GetString()!;
            var live = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
            var current = BeforeD07Traceability(root, path,
                BeforeD07PrereleaseNotes(root, path, BeforeDagObserverSynchronization(root, path, live)));
            Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
            Sha256(BeforeDurableMetadata(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
        }
        foreach (var pair in new[] { ("deltaPath", "deltaSha256"), ("canonicalPath", "canonicalSha256"), ("oldWriterCapturePath", "oldWriterCaptureSha256") })
            Sha256(NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, amendment.GetProperty(pair.Item1).GetString()!))))
                .Should().Be(amendment.GetProperty(pair.Item2).GetString());
        ValidateTaskReference(root, new(MetadataChange, "1.2", CompleteTaskState));
        ValidateTaskReference(root, new(MetadataChange, "1.3", CompleteTaskState));
    }

    private static JsonElement ReadD07Traceability(string root)
    {
        const string path = "verification/tla/durable-coverage/probes/D07/numbered-traceability-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("ab4e31202810e2bba0614c06bbbf0416bf1b2527dbdee75d028ddac99ab723b7");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    internal static string BeforeD07Traceability(string root, string path, string current)
    {
        current = BeforeR07ReplayOwnerSynchronization(root, path, current);
        var row = ReadD07Traceability(root).GetProperty("edits").EnumerateArray()
            .SingleOrDefault(edit => edit.GetProperty("path").GetString() == path);
        if (row.ValueKind == JsonValueKind.Undefined) return current;
        // Historical chains may already hold an earlier approved document. Current
        // successors are checked separately, and only an exact new successor unwinds.
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, "66a260f6", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        var projected = prior;
        foreach (var edit in row.GetProperty("replacements").EnumerateArray())
        {
            var before = edit.GetProperty("before").GetString()!;
            projected.Split(before, StringSplitOptions.None).Should().HaveCount(2);
            projected = projected.Replace(before, edit.GetProperty("after").GetString()!, StringComparison.Ordinal);
        }
        projected.Should().Be(current, "only the exact reviewed D07 numbered successor may unwind");
        return prior;
    }

    private static void ValidateD07Traceability(string root)
    {
        var amendment = ReadD07Traceability(root);
        const string reviewPath = "verification/tla/durable-coverage/D07-numbered-traceability-review.md";
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath)));
        Sha256(review).Should().Be("52a3d8c432a9223a9fa6c192fe45603482b8edec3cbd803e1a6553a8d37f14db");
        review.Should().Contain("APPROVE exact numbered successor").And.Contain("same-authoring-session");
        var rows = amendment.GetProperty("edits").EnumerateArray().ToArray();
        rows.Select(row => row.GetProperty("path").GetString()).Should().BeEquivalentTo(new[]
        {
            "docs/specs/05-requirements-events-waits-timers.md",
            "docs/specs/12-acceptance-criteria.md", "docs/normative-source-map.md"
        });
        foreach (var row in rows)
        {
            var path = row.GetProperty("path").GetString()!;
            var current = BeforeR07ReplayOwnerSynchronization(root, path,
                NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))));
            Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
            Sha256(BeforeD07Traceability(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
        }
        Sha256(NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, amendment.GetProperty("canonicalPath").GetString()!))))
            .Should().Be(amendment.GetProperty("canonicalSha256").GetString());
    }

    private static JsonElement ReadD07PrereleaseNotes(string root)
    {
        const string path = "verification/tla/durable-coverage/probes/D07/prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("8564bddffe09b7e4dc1f53a113320d3e2aa5418d51eb635a4bec13ec99cde6d7");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeD07PrereleaseNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeD07CancellationNotes(root, path, current);
        var row = ReadD07PrereleaseNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, "66a260f6", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed D07 note prefix may precede existing history");
        return prior;
    }

    private static void ValidateD07PrereleaseNotes(string root)
    {
        ValidateD07CancellationNotes(root);
        var row = ReadD07PrereleaseNotes(root);
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        const string reviewPath = "verification/tla/durable-coverage/D07-prerelease-notes-review.md";
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath)));
        Sha256(review).Should().Be("67e6b01e696cbf7f101d5040d95abdd135b885c8f4fbdfd16426546a4623e4fd");
        review.Should().Contain("APPROVE exact prerelease-note successor").And.Contain("same-authoring-session");
        var path = row.GetProperty("path").GetString()!;
        var current = BeforeD07CancellationNotes(root, path, NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))));
        Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeD07PrereleaseNotes(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }

    private static JsonElement ReadD07CancellationNotes(string root)
    {
        const string path = "verification/tla/durable-coverage/probes/D07/cancellation-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("88080a736a2ff9710d290bbee0e1e4aa96d42ba19fc6ccb4afac3a608aacee14");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeD07CancellationNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeR03PrereleaseNotes(root, path, current);
        var row = ReadD07CancellationNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, "d54e2a48b2c53f7596bc782d25efc8596ec6aab8", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed cancellation-note prefix may precede H2");
        return prior;
    }

    private static void ValidateD07CancellationNotes(string root)
    {
        ValidateR03PrereleaseNotes(root);
        var row = ReadD07CancellationNotes(root);
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("baseRevision").GetString().Should().Be("d54e2a48b2c53f7596bc782d25efc8596ec6aab8");
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        const string reviewPath = "verification/tla/durable-coverage/D07-cancellation-notes-review.md";
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath)));
        Sha256(review).Should().Be("4aae4505a0489e699522d6dc2c752ecb23de8f162e0f8ed5bb9369d79443d14a");
        review.Should().Contain("APPROVE exact cancellation-note successor").And.Contain("same-authoring-session");
        var path = row.GetProperty("path").GetString()!;
        var current = BeforeR03PrereleaseNotes(root, path, NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))));
        Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeD07CancellationNotes(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }

    private static JsonElement ReadR06PrereleaseNotes(string root)
    {
        const string path = "verification/tla/resource-coverage/probes/R06/prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("071dcefe8f50c39aff1835061a693e38ae07e919e530afebeb3dac11991388c7");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeR06PrereleaseNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeR07PrereleaseNotes(root, path, current);
        var row = ReadR06PrereleaseNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed R06 note prefix may precede R05 history");
        return prior;
    }

    private static void ValidateR06PrereleaseNotes(string root)
    {
        ValidateR07PrereleaseNotes(root);
        var row = ReadR06PrereleaseNotes(root);
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("baseRevision").GetString().Should().Be("7b402f2b656024bf64a81b39e287acc863c3e81f");
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, row.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(row.GetProperty("reviewSha256").GetString());
        review.Should().Contain("same-authoring-session");
        var current = BeforeR07PrereleaseNotes(root, "docs/prerelease-notes.md",
            NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "docs/prerelease-notes.md"))));
        Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeR06PrereleaseNotes(root, "docs/prerelease-notes.md", current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }

    private static JsonElement ReadR07ReplayOwners(string root)
    {
        const string path = "verification/tla/resource-coverage/probes/R07/replay-owner-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("481716c96131d41025c6e3d4ed869b45998e0284cec74210cbbb103dcf16b30b");
        using var document = JsonDocument.Parse(text);
        var value = document.RootElement.Clone();
        value.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        value.GetProperty("sourceBase").GetString().Should().Be("c458bca464de4beae11731a0382bb7a706cfbe0a");
        value.GetProperty("documents").EnumerateArray().Select(row => row.GetProperty("path").GetString())
            .Should().BeEquivalentTo(new[]
            {
                "docs/specs/09-requirements-management-operations.md",
                "docs/specs/12-acceptance-criteria.md",
                "docs/specs/17-selected-mode-capability-matrix.md",
                "openspec/specs/durable-runtime/spec.md",
                "openspec/specs/quality-and-verification/spec.md"
            }, options => options.WithStrictOrdering());
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, value.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(value.GetProperty("reviewSha256").GetString());
        review.Should().Contain("APPROVE").And.Contain("same-authoring-session");
        return value;
    }

    private static string RequireR07ReplayOwner(string root, JsonElement row, string current)
    {
        var path = row.GetProperty("path").GetString()!;
        // Project only the exact later provider declaration when validating the frozen R07 owner.
        if (path == "docs/specs/17-selected-mode-capability-matrix.md" &&
            Sha256(current) == "dae58ac7e347083c95a37e62d35e1c011a2667a6238c4d566306f59d9a61891c")
        {
            const string journalFence = """
                    // Active lease confirmation fences the verified journal head, including a committed wait-match tail.
                    // A stale head returns Conflict without committing a governance record.
                    ValueTask<ResourceGovernanceAppendResult> AppendIfWorkflowHeadCurrentAsync(
                        ResourceGovernancePartitionId partitionId,
                        long expectedVersion,
                        IReadOnlyList<ResourceGovernanceRecord> records,
                        InstanceId instanceId,
                        long workflowVersion,
                        CancellationToken cancellationToken = default);
                """;
            current = current.Replace("\n\n" + journalFence, "", StringComparison.Ordinal);
        }
        if (Sha256(current) != row.GetProperty("afterSha256").GetString())
            throw new InvalidDataException($"Unreviewed R07 replay owner: {path}");
        var prior = DagFacadeApprovedHistory.TextAt(root, "c458bca464de4beae11731a0382bb7a706cfbe0a", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        var reconstructed = prior;
        foreach (var replacement in row.GetProperty("replacements").EnumerateArray())
        {
            var before = replacement.GetProperty("before").GetString()!;
            var after = replacement.GetProperty("after").GetString()!;
            before.Should().NotBeEmpty();
            reconstructed.Split(before, StringSplitOptions.None).Should().HaveCount(2);
            reconstructed = reconstructed.Replace(before, after, StringComparison.Ordinal);
        }
        reconstructed.Should().Be(current, "only the exact reviewed R07 owner replacements are admitted");
        return prior;
    }

    internal static string BeforeR07ReplayOwnerSynchronization(string root, string path, string current)
    {
        current = BeforeDagObserverSynchronization(root, path, current);
        if (path is not ("docs/specs/09-requirements-management-operations.md" or
            "docs/specs/12-acceptance-criteria.md" or "docs/specs/17-selected-mode-capability-matrix.md" or
            "openspec/specs/durable-runtime/spec.md" or "openspec/specs/quality-and-verification/spec.md")) return current;
        var value = ReadR07ReplayOwners(root);
        var row = value.GetProperty("documents").EnumerateArray()
            .SingleOrDefault(item => item.GetProperty("path").GetString() == path);
        if (row.ValueKind == JsonValueKind.Undefined) return current;
        // Check the live successor even when an earlier projection already supplied a parent buffer.
        var live = BeforeDagObserverSynchronization(root, path, NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))));
        var prior = RequireR07ReplayOwner(root, row, live);
        return current == live ? prior : current;
    }

    private static void ValidateR07ReplayOwnerSynchronization(string root)
    {
        var value = ReadR07ReplayOwners(root);
        foreach (var row in value.GetProperty("documents").EnumerateArray())
        {
            var path = row.GetProperty("path").GetString()!;
            var current = BeforeDagObserverSynchronization(root, path, NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))));
            var prior = RequireR07ReplayOwner(root, row, current);
            BeforeR07ReplayOwnerSynchronization(root, path, current).Should().Be(prior);
            Action rollback = () => RequireR07ReplayOwner(root, row, prior);
            rollback.Should().Throw<InvalidDataException>().WithMessage($"*{path}*");
            Action unrelated = () => RequireR07ReplayOwner(root, row, current + "\nUnreviewed replay owner edit.\n");
            unrelated.Should().Throw<InvalidDataException>().WithMessage($"*{path}*");
        }
    }

    internal static string BeforeR07LegacyResizeCanonical(string root, string path, string current)
    {
        current = BeforeR07ReplayOwnerSynchronization(root, path, current);
        if (path != "openspec/specs/management-and-querying/spec.md") return current;
        const string manifest = "verification/tla/resource-coverage/probes/R07/canonical-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, manifest)));
        Sha256(text).Should().Be("06cb0a96757fbbbc4a49ff7fdb8bd6e156ca3d703d03d87829eeef6cb584ece8");
        using var document = JsonDocument.Parse(text);
        var row = document.RootElement;
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("path").GetString().Should().Be(path);
        var prior = DagFacadeApprovedHistory.TextAt(root, "97f7cca8fc62ad1446f2f13d61f7201fa61db4a5", path);
        var approved = DagFacadeApprovedHistory.TextAt(root, "de595fc7da568ab6cba54f8ff10bd53801dc3b70", path);
        row.GetProperty("baseRevision").GetString().Should().Be("97f7cca8fc62ad1446f2f13d61f7201fa61db4a5");
        row.GetProperty("implementationRevision").GetString().Should().Be("de595fc7da568ab6cba54f8ff10bd53801dc3b70");
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        Sha256(approved).Should().Be(row.GetProperty("afterSha256").GetString());
        if (current != approved) throw new InvalidDataException($"Unreviewed R07 canonical content: {path}");
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, row.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(row.GetProperty("reviewSha256").GetString());
        review.Should().Contain("APPROVE").And.Contain("same-authoring-session");
        return prior;
    }

    private static JsonElement ReadR07PrereleaseNotes(string root)
    {
        const string path = "verification/tla/resource-coverage/probes/R07/prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("69841d5f60a1c1b4e81823ac2905f07fe48d2a0bb98d9079e883f7cff0f9f859");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeR07PrereleaseNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeDurableStateQuerySynchronization(root, path, current);
        var row = ReadR07PrereleaseNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed R07 prefix may precede R06 history");
        return prior;
    }

    private static void ValidateR07PrereleaseNotes(string root)
    {
        var row = ReadR07PrereleaseNotes(root);
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("baseRevision").GetString().Should().Be("97f7cca8fc62ad1446f2f13d61f7201fa61db4a5");
        row.GetProperty("implementationRevision").GetString().Should().Be("de595fc7da568ab6cba54f8ff10bd53801dc3b70");
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, row.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(row.GetProperty("reviewSha256").GetString());
        review.Should().Contain("APPROVE").And.Contain("same-authoring-session");
        var current = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "docs/prerelease-notes.md")));
        Sha256(BeforeDurableStateQuerySynchronization(root, "docs/prerelease-notes.md", current))
            .Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeR07PrereleaseNotes(root, "docs/prerelease-notes.md", current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }

    private static JsonElement ReadR05PrereleaseNotes(string root)
    {
        const string path = "verification/tla/resource-coverage/probes/R05/prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("7eb37846194a4fe474b355d71a89de26d55c920c632b4dc52993419a64765021");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeR05PrereleaseNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeR06PrereleaseNotes(root, path, current);
        var row = ReadR05PrereleaseNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed R05 note prefix may precede R03 history");
        return prior;
    }

    private static void ValidateR05PrereleaseNotes(string root)
    {
        ValidateR06PrereleaseNotes(root);
        var row = ReadR05PrereleaseNotes(root);
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("baseRevision").GetString().Should().Be("79f991a4995e692bc169e5b665bf7656902df71a");
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, row.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(row.GetProperty("reviewSha256").GetString());
        review.Should().Contain("same-authoring-session");
        var current = BeforeR06PrereleaseNotes(root, "docs/prerelease-notes.md", NormalizeLineEndings(File.ReadAllText(Path.Combine(root, "docs/prerelease-notes.md"))));
        Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeR05PrereleaseNotes(root, "docs/prerelease-notes.md", current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }

    private static JsonElement ReadR03PrereleaseNotes(string root)
    {
        const string path = "verification/tla/resource-coverage/probes/R03/prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
        Sha256(text).Should().Be("3a0de68138dded0a131c6f6720c5d0b8eb9d06af033269845a051162f406b658");
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static string BeforeR03PrereleaseNotes(string root, string path, string current)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeR05PrereleaseNotes(root, path, current);
        var row = ReadR03PrereleaseNotes(root);
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        (row.GetProperty("prepend").GetString()! + prior).Should().Be(current,
            "only the exact reviewed R03 note prefix may precede the existing history");
        return prior;
    }

    private static void ValidateR03PrereleaseNotes(string root)
    {
        ValidateR05PrereleaseNotes(root);
        var row = ReadR03PrereleaseNotes(root);
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("baseRevision").GetString().Should().Be("7f4363730b86954f3a40f0dc6701cb4ca341ddd2");
        row.GetProperty("implementationRevision").GetString().Should().Be("f0a2464885f5487ac55b6ad6f66301a0f42a223d");
        row.GetProperty("path").GetString().Should().Be("docs/prerelease-notes.md");
        // The source review supplies behavior and old-writer context. The exact
        // note/projection successor is reviewed separately in the R03 closeout.
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, row.GetProperty("reviewPath").GetString()!)));
        Sha256(review).Should().Be(row.GetProperty("reviewSha256").GetString());
        review.Should().Contain("same-authoring-session");
        var path = row.GetProperty("path").GetString()!;
        var current = BeforeR05PrereleaseNotes(root, path, NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))));
        Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
        Sha256(BeforeR03PrereleaseNotes(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
    }
}
