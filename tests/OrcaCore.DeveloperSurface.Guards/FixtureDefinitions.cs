using System.Text.Json;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed record ExpectedRedScenario(
    string Id,
    string TaskId,
    string Contract,
    string ExpectedFailure,
    string TurnsGreenTask);

public sealed record PackageConsumerFixture(
    string Id,
    string Project,
    string[] Packages,
    string[] TransitivePackages,
    int TurnsGreenSection,
    string? TurnsGreenTask,
    string? GuardTask);

public sealed record GuardScenario(
    string Id,
    string TaskId,
    string Setup,
    string Assertion,
    string ExpectedRed,
    string TurnsGreenTask);

internal static class FixtureDefinitions
{
    internal static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "OrcaCore.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    internal static T Read<T>(string relativePath)
    {
        var path = Path.Combine(RepositoryRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException($"Fixture '{relativePath}' is empty.");
    }
}

// The pre-2.4 receipts pin whole documents and individual requirement blocks.
// Authenticate the actual files first. Only historical checks use the prior spelling.
internal static class OpenSpec24History
{
    private const string Fixture = "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-24.json";
    private const string Digest = "0c398e976c8228b3c58af0c813cc9beabbc1e0eb6f0872cf409c279d1be40bf1";
    private const string Scope = "\n\n#### Scenario: Contract checks across all cases\n";
    private const string Detail = "without a separate example\n\n";
    private const string Purpose = "Define how workflows compile into stable plans, how the runtime schedules fibers and joins, and how structured execution preserves ordering and bounded concurrency.";
    private const string OriginalPurpose = "TBD - created by archiving change adopt-structured-fiber-execution. Update Purpose after archive.";

    private sealed record Edit(string Heading, string? Join, string[]? Predecessor);
    private sealed record Document(string Original, string Current, Edit[] Edits);
    private static readonly string Root = FixtureDefinitions.RepositoryRoot();
    private static readonly Lazy<Dictionary<string, Document>> Documents = new(Load);

    private static Dictionary<string, Document> Load()
    {
        var json = ReadLive(Path.Combine(Root, Fixture));
        Verify(Fixture, json, Digest);
        return JsonSerializer.Deserialize<Dictionary<string, Document>>(json)!;
    }

    private static void Verify(string path, string text, string expected)
    {
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text)));
        if (actual != expected)
            throw new InvalidDataException($"Unexpected OpenSpec content at {path}: {actual}, expected {expected}.");
    }

    // The migration's predecessor checks require its exact input. Verify both sides
    // of each later edit. Ownership and typed event rows are read from the live specs.
    private sealed record Undo(int Start, int Length, string Previous);
    private sealed record Amendment(string Current, string Original, Undo[] Edits);
    private static readonly Lazy<Dictionary<string, Amendment>> Amendments = new(() =>
        ReadAmendments("instance-owner-canonical.json",
            "2ff8bd5b26040a4eec884f7d7216048b736ed27a026cdce026ac293a52ac4ac4"));
    private static readonly Lazy<Dictionary<string, Amendment>> TypedEvents = new(() =>
        ReadAmendments("typed-event-canonical.json",
            "3d589046b84dec79e3b1d0f0c6d370b6fa55671138e6a0d017ab46004f154e26"));

    private static readonly Lazy<Dictionary<string, Amendment>> DeadLetters = new(() =>
        ReadAmendments("dead-letter-canonical.json",
            "7c65538f95085afbc8db2d562ce505d4dbe94eab9fdf160cf9198878a6b3ed77"));

    // Shared waits added a second timeout shape after the typed-event amendment.
    private static readonly Lazy<Dictionary<string, Amendment>> SubscriptionTimeout = new(() =>
        ReadAmendments("subscription-timeout-canonical.json",
            "6c9303930227123c2c35dee939a8fd5185cce3aceb3389b185a583ea999a430d"));

    // Preserve the reviewed pre-split blocks while validating both sides of the
    // OpenSpec 2.4 scenario changes. Live deltas are still compared to live specs.
    private static readonly Lazy<Dictionary<string, Amendment>> StrictScenarios = new(() =>
        ReadAmendments("strict-canonical.json",
            "c1b238886f7d6c055b9f4421f3b026fdf9a61010b4abc451fefdf90fb9c3e991"));

    private static readonly Lazy<Dictionary<string, Amendment>> ProtectedLifecycle = new(() =>
        ReadAmendments("protected-lifecycle-canonical.json",
            "e60b8ac20c095e0a0ce31bec93768c4455cb7c9bea271d0558f1b09c629e3636"));

    private static readonly Lazy<Dictionary<string, Amendment>> StorageIsolation = new(() =>
        ReadAmendments("storage-isolation-canonical.json",
            "8c07dc827b65aec341da287eef4e4be36e64e7db105447251d601dccb28c42b5"));

    private static readonly Lazy<Dictionary<string, Amendment>> StorageActivation = new(() =>
        ReadAmendments("storage-activation-guides.json",
            "0b6b69d73ae1e0bf039bb439f45f650241369e4cb645a6ed802d3683e59522da"));

    private static readonly Lazy<Dictionary<string, Amendment>> ProviderOptimization = new(() =>
        ReadAmendments("provider-optimization-canonical.json",
            "3112018d357a959acb4f4691422c1c6a254f3251a0b4f2a94d41db580bfb8946"));

    private static readonly Lazy<Dictionary<string, Amendment>> StorageScenarios = new(() =>
        ReadAmendments("storage-scenarios-canonical.json",
            "cd191dc8a84fcb2d5d7dd4d4ff95306db335a1c870a45fa231ecb161580cdb89"));

    private static readonly Lazy<Dictionary<string, Amendment>> ExecutionResources = new(() =>
        ReadAmendments("execution-resources-canonical.json",
            "a546d75668d5f9743eab613f4c905cff5bb5e1b31b5ce881427a680274872fbe"));

    private static readonly Lazy<Dictionary<string, Amendment>> DurableTerminal = new(() =>
        ReadAmendments("durable-terminal-canonical.json",
            "820f4c0bb983a569cd572e5a0caba52f1ad5a00219398243ba4c0a92776201f6"));

    private static readonly Lazy<Dictionary<string, Amendment>> DurableTerminalGuidance = new(() =>
        ReadAmendments("durable-terminal-guidance.json",
            "83c2d8ef61fb2ea0f03d8a31a7f40703eb7f7fb79ba0c9506ea33a7e54212687"));

    private static readonly Lazy<Dictionary<string, Amendment>> WaitingFailure = new(() =>
        ReadAmendments("waiting-failure-canonical.json",
            "b896653fb10ce8cbd4b8874a979525486cb769bc95d271732d86a7514e1b6ae1"));

    internal static void VerifyWaitingFailure()
    {
        foreach (var path in WaitingFailure.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> InternalLifecycle = new(() =>
        ReadAmendments("internal-lifecycle-canonical.json",
            "4d166a2e40ed2ec832f72f6d575d2658a91239b9ccc38f74011425316b384918"));

    internal static void VerifyInternalLifecycle()
    {
        foreach (var path in InternalLifecycle.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> OutboxSettlement = new(() =>
        ReadAmendments("outbox-settlement-canonical.json",
            "ab880c8c0b399d626fee0a845d86038ae60b2dc84bca4d5b9c9dd0a5f4c2051a"));

    internal static void VerifyOutboxSettlement()
    {
        foreach (var path in OutboxSettlement.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> LeaseConfirmation = new(() =>
        ReadAmendments("lease-confirmation-canonical.json",
            "ff1f9476f091990ffb3de9e5703d34dcc7e79ded071b26af3ef83f64dbcdb3c7"));

    internal static void VerifyLeaseConfirmation()
    {
        foreach (var path in LeaseConfirmation.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    internal static void VerifyDurableTerminal()
    {
        foreach (var path in DurableTerminal.Value.Keys.Union(DurableTerminalGuidance.Value.Keys))
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    internal static void VerifyStorageIsolation()
    {
        foreach (var path in StorageIsolation.Value.Keys.Union(StorageActivation.Value.Keys)
                     .Union(ProviderOptimization.Value.Keys).Union(StorageScenarios.Value.Keys).Union(ExecutionResources.Value.Keys))
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> PreRcDocumentation = new(() =>
        ReadAmendments("pre-rc-documentation-canonical.json",
            "3756b4f9740d85d694a6a465a7d6302ee7840349d5df6763f78b375c2532beb4"));

    internal static void VerifyPreRcDocumentation()
    {
        foreach (var path in PreRcDocumentation.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> DurableGroupingAndHostPolicy = new(() =>
        ReadAmendments("durable-grouping-host-policy-canonical.json",
            "2aa2972aa0c01d24cb036313d6b5c23fcc818af7d6d2f334c8720373b04e1f7e"));

    internal static void VerifyDurableGroupingAndHostPolicy()
    {
        foreach (var path in DurableGroupingAndHostPolicy.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static readonly Lazy<Dictionary<string, Amendment>> LocalExecutionAndDagReplay = new(() =>
        ReadAmendments("local-execution-dag-replay-canonical.json",
            "f302dde2e714f8b797aa7a6755c702915b95b3088572f6778adda8b12bb9b819"));

    internal static void VerifyLocalExecutionAndDagReplay()
    {
        foreach (var path in LocalExecutionAndDagReplay.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    private static Dictionary<string, Amendment> ReadAmendments(string file, string hash)
    {
        var name = $"tests/OrcaCore.DeveloperSurface.Guards/Fixtures/{file}";
        var text = ReadLive(Path.Combine(Root, name));
        Verify(name, text, hash);
        return JsonSerializer.Deserialize<Dictionary<string, Amendment>>(text)!;
    }

    internal static void VerifyProtectedLifecycleAmendments()
    {
        foreach (var path in ProtectedLifecycle.Value.Keys)
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    internal static void VerifyTypedEventAmendments()
    {
        foreach (var path in TypedEvents.Value.Keys.Union(DeadLetters.Value.Keys)
                     .Union(SubscriptionTimeout.Value.Keys).Union(StrictScenarios.Value.Keys))
            _ = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
    }

    internal static string BeforeTypedEvents(string path, string live)
    {
        var reviewed = Revert(WaitingFailure.Value, path, live);
        reviewed = Revert(InternalLifecycle.Value, path, reviewed);
        reviewed = Revert(OutboxSettlement.Value, path, reviewed);
        reviewed = Revert(ExecutionResources.Value, path, reviewed);
        reviewed = Revert(LeaseConfirmation.Value, path, reviewed);
        reviewed = Revert(DurableTerminalGuidance.Value, path, reviewed);
        reviewed = Revert(DurableTerminal.Value, path, reviewed);
        reviewed = Revert(StorageScenarios.Value, path, reviewed);
        reviewed = Revert(ProviderOptimization.Value, path, reviewed);
        reviewed = Revert(StorageActivation.Value, path, reviewed);
        reviewed = Revert(StorageIsolation.Value, path, reviewed);
        reviewed = Revert(PreRcDocumentation.Value, path, reviewed);
        reviewed = Revert(DurableGroupingAndHostPolicy.Value, path, reviewed);
        reviewed = Revert(LocalExecutionAndDagReplay.Value, path, reviewed);
        reviewed = Revert(ProtectedLifecycle.Value, path, reviewed);
        reviewed = Revert(StrictScenarios.Value, path, reviewed);
        reviewed = Revert(SubscriptionTimeout.Value, path, reviewed);
        reviewed = Revert(DeadLetters.Value, path, reviewed);
        return Revert(TypedEvents.Value, path, reviewed);
    }

    internal static string BeforeOwnership(string path, string live) =>
        Revert(Amendments.Value, path, BeforeTypedEvents(path, live));

    private static bool IsAmended(string path) =>
        WaitingFailure.Value.ContainsKey(path) ||
        InternalLifecycle.Value.ContainsKey(path) ||
        OutboxSettlement.Value.ContainsKey(path) ||
        ExecutionResources.Value.ContainsKey(path) ||
        LeaseConfirmation.Value.ContainsKey(path) ||
        DurableTerminalGuidance.Value.ContainsKey(path) || DurableTerminal.Value.ContainsKey(path) ||
        StorageScenarios.Value.ContainsKey(path) ||
        ProviderOptimization.Value.ContainsKey(path) ||
        StorageActivation.Value.ContainsKey(path) ||
        StorageIsolation.Value.ContainsKey(path) ||
        PreRcDocumentation.Value.ContainsKey(path) ||
        DurableGroupingAndHostPolicy.Value.ContainsKey(path) || LocalExecutionAndDagReplay.Value.ContainsKey(path) ||
        ProtectedLifecycle.Value.ContainsKey(path) ||
        StrictScenarios.Value.ContainsKey(path) ||
        SubscriptionTimeout.Value.ContainsKey(path) ||
        DeadLetters.Value.ContainsKey(path) ||
        TypedEvents.Value.ContainsKey(path) || Amendments.Value.ContainsKey(path);

    private static string Revert(Dictionary<string, Amendment> amendments, string path, string live)
    {
        if (!amendments.TryGetValue(path, out var amendment)) return live;
        Verify(path, live, amendment.Current);
        foreach (var edit in amendment.Edits)
            live = live.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Previous);
        Verify(path, live, amendment.Original);
        return live;
    }

    internal static string ReadAllText(string path)
    {
        if (Path.GetFileName(path) != "spec.md")
        {
            var documentPath = Path.GetRelativePath(Root, path).Replace('\\', '/');
            if (IsAmended(documentPath))
                return BeforeOwnership(documentPath, ReadLive(path));
            return File.ReadAllText(path);
        }
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        return Documents.Value.TryGetValue(relative, out var document)
            ? Reconstruct(relative, document, BeforeOwnership(relative, ReadLive(path)))
            : BeforeOwnership(relative, ReadLive(path));
    }

    internal static byte[] ReadAllBytes(string path)
    {
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        if (!Documents.Value.TryGetValue(relative, out var document))
            return IsAmended(relative)
                ? System.Text.Encoding.UTF8.GetBytes(BeforeOwnership(relative, ReadLive(path)))
                : File.ReadAllBytes(path);
        var bytes = File.ReadAllBytes(path);
        var live = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        return System.Text.Encoding.UTF8.GetBytes(Reconstruct(relative, document, BeforeOwnership(relative, live.ReplaceLineEndings("\n"))));
    }

    private static string ReadLive(string path) =>
        new System.Text.UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)).ReplaceLineEndings("\n");

    private static string Reconstruct(string path, Document document, string live)
    {
        Verify(path, live, document.Current);
        var prior = live;
        foreach (var edit in document.Edits)
        {
            var start = prior.IndexOf("### Requirement: " + edit.Heading + "\n", StringComparison.Ordinal);
            if (start < 0) throw new InvalidDataException($"Missing {edit.Heading} in {path}");
            var body = prior.IndexOf('\n', start) + 1;
            if (edit.Predecessor is not null)
            {
                // A superseded MODIFIED delta now carries its complete successor.
                var length = Requirement(prior, edit.Heading).Length;
                prior = prior[..start] + string.Join('\n', edit.Predecessor) + prior[(start + length)..];
            }
            else
            {
                var scenario = prior.IndexOf(Scope, body, StringComparison.Ordinal);
                if (scenario < 0) throw new InvalidDataException($"Missing scope for {edit.Heading} in {path}");
                var detail = prior.IndexOf(Detail, scenario, StringComparison.Ordinal);
                if (detail < 0) throw new InvalidDataException($"Missing constraints for {edit.Heading} in {path}");
                detail += Detail.Length;
                prior = prior[..(edit.Join == "" ? body : scenario)] + edit.Join + prior[detail..];
            }
        }
        if (path == "openspec/specs/structured-fiber-execution/spec.md")
            prior = prior.Replace(Purpose, OriginalPurpose, StringComparison.Ordinal);
        Verify(path, prior, document.Original);
        return prior;
    }

    internal static void VerifyMigration()
    {
        foreach (var (path, document) in Documents.Value)
        {
            var live = BeforeOwnership(path, ReadLive(Path.Combine(Root, path)));
            var prior = Reconstruct(path, document, live);
            // A retained historical document must never be accepted in place of the live spec.
            Xunit.Assert.Throws<InvalidDataException>(() => Reconstruct(path, document, prior));
            foreach (var edit in document.Edits.Where(e => e.Predecessor is not null))
            {
                var capability = path.Split('/')[4];
                var canonical = File.ReadAllText(Path.Combine(Root, "openspec", "specs", capability, "spec.md"))
                    .ReplaceLineEndings("\n");
                canonical = BeforeOwnership($"openspec/specs/{capability}/spec.md", canonical);
                if (Requirement(canonical, edit.Heading) != Requirement(live, edit.Heading))
                    throw new InvalidDataException($"Superseded delta diverged from its approved successor in {path}");
            }
        }
    }

    private static string Requirement(string text, string heading)
    {
        var start = text.IndexOf("### Requirement: " + heading + "\n", StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException($"Missing requirement {heading}");
        var end = System.Text.RegularExpressions.Regex.Match(text[start..], @"\n#{2,3} ");
        return (end.Success ? text.Substring(start, end.Index) : text[start..]).TrimEnd();
    }
}
