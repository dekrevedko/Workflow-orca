using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed class DagStreamIdentitySliceGuards
{
    private const string FingerprintAmendmentRegistrySha256 = "88af7f6095c69698eea6a1162c8557df21fb3ef8898e29a230e45ec14d15d8ac";
    private const string CanonicalContentRecordSha256 = "6ff822b228d1881d84c66a295f330e220a3a2fc4592b11687a2200f912e1344f";
    private const string BeforeFifoResizeRecordSha256 = "08287a8f89ccac61836c134f52496c7f819785c9ff6db2bb4fb4c3053a1c2f69";
    private const string RecoveryOnlyRecordSha256 = "a966d44cf259a0a42a65897e641a1cff5ef0ba62de26d7da9841c066e5aaf681";
    private const string ScopedGrantOnlyRecordSha256 = "da20aac016a38f50b49a0351014c8f3586e3758f46f097a70723cf267435ee87";
    private const string BeforeRecoveryRecordSha256 = "29d52b6fff13244113ebc2fb4a0a0d2cd259cac2198b7bbee94489d04cbab0cd";
    private const string BeforeObservationRecordSha256 = "fbe6e9fda13d6fc15e43a91cfc1d2c1c6092f5647dd8d1090378162a1250ad35";
    private const string BeforeValueFidelityRecordSha256 = "5e8912767a76359985618550eb412789c06512ee731cd116d39ca24598d2bfb9";
    private const string ValueFidelitySync = "4a5949719cf8dbc138487d8c02ab9187881e42a4";
    private const string ApprovedOrcaCoreApiSha256 = "a8bb583860fd8744b018273911fe65b1c899926d70e501efb773ccfbf5588f3e";
    private const string BaseCommit = "89e3b18aed62446583211478f1eb8545e4fb85ed";
    private static readonly TransitionEvidence ApprovedTransition = new(
        "1770b2b979ca8f8c4b385637ddabe5d28c45dbb2",
        "61b5900c0a6a87c34429e15c9cad7832d891c615",
        "18bf8656fdbcbf061d4f223afca6ed438efee3ea",
        "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-atomic-canonical-transition-independent-review-verdict-2026-10-06.md",
        "e89e7066308bc906e6b94b073828471f8481a11b919ea711df1e89f55018cca6");

    [Fact]
    public void CanonicalFiles_AllTextIncludingUnownedRequirementsIsReviewPinned()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        using var fixture = ReadFixture(root, "openspec-provenance-checkpoint.json");
        var expected = fixture.RootElement.GetProperty("canonicalContents").Deserialize<CanonicalFile[]>(JsonOptions)!;
        var projected = Directory.EnumerateDirectories(Path.Combine(root, "openspec", "specs"))
            .Select(directory => Path.GetRelativePath(root, Path.Combine(directory, "spec.md")).Replace('\\', '/'))
            .ToDictionary(path => path, path => OpenSpecCorpusGuards.BeforeR07LegacyResizeCanonical(root, path,
                Normalize(OpenSpec24History.ReadAllText(Path.Combine(root, path)))), StringComparer.Ordinal);
        var actual = Directory.EnumerateDirectories(Path.Combine(root, "openspec", "specs"))
            .Select(directory => Path.GetRelativePath(root, Path.Combine(directory, "spec.md")).Replace('\\', '/'))
            .Order(StringComparer.Ordinal)
            .Select(path => Content(path, projected[path]))
            .ToArray();
        RequireSameInventory(expected, actual);
        var record = ContentRecord(actual);
        var data = fixture.RootElement;
        data.GetProperty("canonicalContentRecordFormat").GetString().Should().Be(
            "path\\tLF-normalized UTF-8 bytes\\tSHA-256; ordinal path order, LF rows and one final LF");
        actual.Should().HaveCount(17);
        data.GetProperty("canonicalContentCount").GetInt32().Should().Be(actual.Length);
        data.GetProperty("canonicalContentBytes").GetInt32().Should().Be(Encoding.UTF8.GetByteCount(record));
        Hash(record).Should().Be("b073aa229e017e7d793b59481890a9a92022318fd7ea767b3e95965ea1e346ac",
            "whole canonical text is pinned for this owner-authorized review candidate; unrelated edits remain forbidden");
        data.GetProperty("canonicalContentSha256").GetString().Should().Be("b073aa229e017e7d793b59481890a9a92022318fd7ea767b3e95965ea1e346ac");
        const string metadata = "openspec/specs/durable-resume-metadata/spec.md";
        actual.Single(row => row.Path == metadata).Sha256.Should().Be("860b9641033e9a960428520293db45087249352bf5bd0ea4a34f0f1cef1cbc72");
        actual = actual.Where(row => row.Path != metadata).ToArray();
        expected = expected.Where(row => row.Path != metadata).ToArray();
        Hash(ContentRecord(actual)).Should().Be("3092a5c99ea02142647a91a08663ba1daea63bc8d78970b4720540197a4e91ce");
        const string continuation = "openspec/specs/ephemeral-continuation-ownership/spec.md";
        actual.Single(row => row.Path == continuation).Should().Be(Content(continuation,
            DagFacadeApprovedHistory.TextAt(root, "efc2694ceb93e2bf2a9fe56c544301a1ac9a9142", continuation)));
        actual = actual.Where(row => row.Path != continuation).ToArray();
        expected = expected.Where(row => row.Path != continuation).ToArray();
        Hash(ContentRecord(actual)).Should().Be(CanonicalContentRecordSha256);

        const string pilotPath = "openspec/specs/wait-ownership-model-verification/spec.md";
        var beforePilot = actual.Where(row => row.Path != pilotPath).ToArray();
        var beforeSqlSupport = beforePilot.Select(row =>
        {
            var live = projected[row.Path];
            var beforeWake = OpenSpecCorpusGuards.BeforeAddressedWake(root, row.Path, live);
            return Content(row.Path, OpenSpecCorpusGuards.BeforeSqlSupport(root, row.Path, beforeWake));
        }).ToArray();
        Hash(ContentRecord(beforeSqlSupport)).Should().Be("d044dffd8b055221650774485085fa1e9198ed5785e80e0ab32f595e7fda26db");
        const string deltaPath = "openspec/changes/archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla/specs/wait-ownership-model-verification/spec.md";
        var archived = Normalize(File.ReadAllText(Path.Combine(root, deltaPath)));
        Hash(archived).Should().Be("6e7fc12cff3640cc2d958978d317e503ae0b9613bdf788767bfc9f9cfba93ee2", "the six archived requirements retain the reviewed delta");
        var canonical = Normalize(OpenSpec24History.ReadAllText(Path.Combine(root, pilotPath)));
        var sections = canonical.Split("## Requirements\n\n", StringSplitOptions.None);
        sections.Should().HaveCount(2);
        sections[1].Should().Be(
            archived["## ADDED Requirements\n\n".Length..]);

        // Reconstruct the pre-sync inventory using the four documents from the reviewed
        // contract's parent. Both whole-document inventories must match their source pins.
        var changedPaths = Git(root, "diff", "--name-only", ValueFidelitySync + "^", ValueFidelitySync, "--", "openspec/specs")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        changedPaths.Should().Equal(
            "openspec/specs/developer-facing-surface/spec.md",
            "openspec/specs/quality-and-verification/spec.md",
            "openspec/specs/workflow-authoring/spec.md",
            "openspec/specs/workflow-contracts/spec.md");
        var beforeRecovery = beforePilot.Select(row =>
        {
            var live = projected[row.Path];
            return Content(row.Path, OpenSpecCorpusGuards.BeforeRecoverySynchronization(root, row.Path, live));
        }).ToArray();
        Hash(ContentRecord(beforeRecovery)).Should().Be(BeforeRecoveryRecordSha256);
        const string grantPath = "openspec/specs/durable-runtime/spec.md";
        var grantIndex = Array.FindIndex(beforePilot, row => row.Path == grantPath);
        var liveGrant = projected[grantPath];
        var beforeResize = beforeSqlSupport.ToArray();
        beforeResize[grantIndex] = Content(grantPath, OpenSpecCorpusGuards.BeforeFifoResizeSynchronization(root, liveGrant));
        Hash(ContentRecord(beforeResize)).Should().Be(BeforeFifoResizeRecordSha256);
        var recoveryOnly = beforeSqlSupport.ToArray();
        recoveryOnly[grantIndex] = Content(grantPath, OpenSpecCorpusGuards.BeforeScopedGrantAdmission(root, grantPath, liveGrant));
        Hash(ContentRecord(recoveryOnly)).Should().Be(RecoveryOnlyRecordSha256);
        var grantOnly = beforeRecovery.ToArray();
        grantOnly[grantIndex] = Content(grantPath, DagFacadeApprovedHistory.TextAt(root, "a0cc173085774b71fd121094e0a6e0016842cf86", grantPath));
        Hash(ContentRecord(grantOnly)).Should().Be(ScopedGrantOnlyRecordSha256);
        var beforeObservation = beforePilot.Select(row =>
        {
            var live = projected[row.Path];
            return Content(row.Path, OpenSpecCorpusGuards.BeforeObservationCanonicalFile(root, row.Path, live));
        }).ToArray();
        Hash(ContentRecord(beforeObservation)).Should().Be(BeforeObservationRecordSha256);
        var prior = beforeObservation.ToArray();
        foreach (var path in changedPaths)
        {
            var index = Array.FindIndex(beforePilot, row => row.Path == path);
            beforeObservation[index].Should().Be(Content(path, DagFacadeApprovedHistory.TextAt(root, ValueFidelitySync, path)));
            prior[index] = Content(path, DagFacadeApprovedHistory.TextAt(root, ValueFidelitySync + "^", path));
        }
        Hash(ContentRecord(prior)).Should().Be(BeforeValueFidelityRecordSha256);

        // Edit only the preamble in a document with a reviewed successor. Its requirements
        // still match the delta, but the unowned text must fail the whole-document guard.
        var unownedEdit = actual.ToArray();
        var target = Array.FindIndex(actual, row => row.Path == changedPaths[0]);
        var approvedText = Normalize(OpenSpec24History.ReadAllText(Path.Combine(root, changedPaths[0])));
        unownedEdit[target] = Content(changedPaths[0], "# Unreviewed preamble\n" + approvedText);
        Action drift = () => RequireSameInventory(expected, unownedEdit);
        drift.Should().Throw<InvalidDataException>().WithMessage($"*{changedPaths[0]}*");
        Action missing = () => RequireSameInventory(expected, actual[1..]);
        missing.Should().Throw<InvalidDataException>().WithMessage($"*{actual[0].Path}*");
    }

    [Fact]
    public void CanonicalTransitionApproval_BindsTheActualCheckpointAndVerdictAddition()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        using var registry = ReadFixture(root, "post-gate-amendment-path.json");
        var evidence = registry.RootElement.GetProperty("approvedDagRunTransitionEvidence")
            .Deserialize<TransitionEvidence>(JsonOptions)!;
        evidence.Should().Be(ApprovedTransition);
        ValidateReviewEvidence(root, evidence);
        ValidateApprovedFingerprintAmendment(root, registry.RootElement);
    }

    [Fact]
    public void FingerprintAmendmentApproval_BindsTheActualCheckpointAndVerdictAddition()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        using var registry = ReadFixture(root, "post-gate-amendment-path.json");
        var amendment = registry.RootElement.GetProperty("dagRunFingerprintContractAmendment");
        amendment.GetProperty("stage").GetString().Should().Be("Approved",
            "the next source target must consume the independently checkpointed fingerprint contract");
        var evidence = amendment.GetProperty("approval").Deserialize<TransitionEvidence>(JsonOptions)!;
        evidence.Should().Be(new TransitionEvidence(
            "a6f02fa5be9c31db232e3582d2f77d35acf86639",
            "dcf4337daffef0630f917f57d563011e43d330ec",
            "3c2cd9606db6e4380b148c5f8dd3503e367f255f",
            "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-fingerprint-contract-amendment-independent-review-verdict-2026-10-15.md",
            "f8c0082e190d5656211caf5e76c318f5044b370524caad053287097aecfda3c2"));
        ValidateReviewEvidence(root, evidence);
    }

    [Fact]
    public void Task21ProtocolProviderCandidate_PreservesApprovedHistoryAndOnlyAddsReleased()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        const string artifacts = "openspec/changes/admit-durable-dag-run-progression/artifacts/";
        Hash(Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-errata-2026-10-29.md"))))
            .Should().Be("3a54776a91cd4a6ca5ef04dcd94f3e04af80ee25e4400485fcac009091739d98", "the combined source/errata review target must remain explicit");
        Hash(Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-api-candidate-2026-10-29.md"))))
            .Should().Be("cbe6395a2fc19dcd43a40c365c1e7425aada685a6a6dd8a377ea2137d4694581", "the combined source/errata review target must remain explicit");
        Hash(Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-signatures-2026-10-29.cs"))))
            .Should().Be("17576395ef39391c315c451d3ac80b3ead3ccac3d40639f6202e5a41bf7644df", "the combined source/errata review target must remain explicit");
        Hash(Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-implementation-2026-10-29.md"))))
            .Should().Be("6abef26faf792487e2f418692cf4a427c378e7e7b51c5f030d47a26c036eb76f", "the combined source/errata review target must remain explicit");
        using var registry = ReadFixture(root, "post-gate-amendment-path.json");
        Hash(JsonSerializer.Serialize(registry.RootElement.GetProperty("dagRunProtocolProviderErrataCandidate")))
            .Should().Be("5b3b72868785af81dc5b81683e9394006283c282c088db7feb3a2597aa7919de", "the combined candidate is proposed, never self-approved by a green lane");
        var priorSignatures = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-fingerprint-amendment-signatures-2026-10-14.cs")));
        var signatures = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-signatures-2026-10-29.cs")));
        signatures.Should().Be(priorSignatures.Replace(
            "public enum DagRunLeaseOutcomeV1 { Granted, Queued, OwnerBusy, StaleFence, NotFound, Terminal }",
            "public enum DagRunLeaseOutcomeV1 { Granted, Queued, OwnerBusy, StaleFence, NotFound, Terminal, Released }", StringComparison.Ordinal));
        var priorCatalog = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-exact-api-additions-fingerprint-amendment-2026-10-14.md")));
        var candidate = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-protocol-provider-api-candidate-2026-10-29.md")));
        var expected = CatalogApiKeys(priorCatalog[priorCatalog.IndexOf("## OrcaCore.Runtime.Protocol\n", StringComparison.Ordinal)..]);
        const string leaseType = "type public enum OrcaCore.Abstractions.Providers.Dag.DagRunLeaseOutcomeV1 : [System.Private.CoreLib]System.Int32";
        expected.Add(leaseType + "\t  field public const [OrcaCore.Provider.Abstractions]OrcaCore.Abstractions.Providers.Dag.DagRunLeaseOutcomeV1 Released = 6");
        CatalogApiKeys(candidate).Should().BeEquivalentTo(expected);
        foreach (var provider in new[] { "InMemory", "PostgreSql", "SqlServer" })
        {
            var project = XDocument.Load(Path.Combine(root,"src","OrcaCore.Providers."+provider,"OrcaCore.Providers."+provider+".csproj"));
            var includes = project.Descendants("ItemGroup").Single(g => (string?)g.Attribute("Label") == "DagRunPrivate")
                .Elements("Compile").Select(c => ((string)c.Attribute("Include")!).Replace('\\','/')).ToArray();
            var links = new List<string> { "../OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs", "../OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs" };
            if (provider != "InMemory")
            {
                links.Add("../OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs");
                links.Add("../OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.Pressure.cs");
            }
            includes.Should().Equal(links,"private implementation sources must be compiled by their exact owning providers");
        }
        var contractProject = XDocument.Load(Path.Combine(root,"src","OrcaCore.Provider.Abstractions","OrcaCore.Provider.Abstractions.csproj"));
        contractProject.Descendants("Compile").Select(e => ((string?)e.Attribute("Remove"))?.Replace('\\','/'))
            .Where(s => s is not null).Should().Equal("Dag/Internal/**/*.cs");
        ValidateTask21SourceScope(root);
        foreach (var assembly in new[] { "OrcaCore.Runtime.Protocol", "OrcaCore.Provider.Abstractions" })
        {
            var path = "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/" + assembly + ".api.txt";
            var before = ApiKeys(Normalize(Git(root, "show", "82811cd41aae577d8a1ae13258790d3da0c30d72:" + path)));
            // This proves the historical DAG admission; exhaustive live API guards cover later additions.
            var actual = ApiKeys(DagFacadeApprovedHistory.TextAt(root, DagFacadeApprovedHistory.Merge, path));
            before.Except(actual).Should().BeEmpty("this slice removes no existing public key");
            var allowed = CatalogApiKeys(candidate.Split("## " + assembly + "\n", StringSplitOptions.None)[1].Split("\n## ", StringSplitOptions.None)[0]);
            actual.Except(before).Should().BeEquivalentTo(allowed.Except(before));
        }
    }

    private static void ValidateTask21SourceScope(string root)
    {
        var changed = Git(root,"diff","--name-only","82811cd41aae577d8a1ae13258790d3da0c30d72","f62b0aafd8beeb69aa28efaba0f25413c4970b3b","--","src")
            .Split('\n',StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        changed.Should().Equal(new[]
        {
            "src/OrcaCore.Durable.Hosting/Services/OrcaCoreOutboxPumpHostedService.cs",
            "src/OrcaCore.Engine.Durable/Diagnostics/OrcaCoreDurableDiagnostics.cs",
            "src/OrcaCore.Engine.Durable/Outbox/DurableOutboxPump.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunAppendV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunDiscoveryRequestV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunDiscoveryV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunFenceV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunLeaseOutcomeV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunLeasePurposeV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunLeaseRequestV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunLeaseResultV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunSubscribeOutcomeV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunSubscribeResultV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/DagRunSubscriptionV1.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunSqlStore.cs",
            "src/OrcaCore.Provider.Abstractions/Dag/Internal/DagRunStoreRules.cs",
            "src/OrcaCore.Provider.Abstractions/OrcaCore.Provider.Abstractions.csproj",
            "src/OrcaCore.Provider.Abstractions/ProviderCommitContracts.cs",
            "src/OrcaCore.Provider.Abstractions/ProviderPorts.cs",
            "src/OrcaCore.Provider.Abstractions/WorkflowOperationalModels.cs",
            "src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.Dag.cs",
            "src/OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs",
            "src/OrcaCore.Providers.InMemory/OrcaCore.Providers.InMemory.csproj",
            "src/OrcaCore.Providers.PostgreSql/Migrations/001_initial.sql",
            "src/OrcaCore.Providers.PostgreSql/OrcaCore.Providers.PostgreSql.csproj",
            "src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.Dag.cs",
            "src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.Operational.cs",
            "src/OrcaCore.Providers.PostgreSql/PostgreSqlWorkflowStore.cs",
            "src/OrcaCore.Providers.SqlServer/Internal/SqlServerStateDocumentStore.cs",
            "src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStateEngine.cs",
            "src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.Dag.cs",
            "src/OrcaCore.Providers.SqlServer/Internal/SqlServerWorkflowStore.cs",
            "src/OrcaCore.Providers.SqlServer/Migrations/001_initial.sql",
            "src/OrcaCore.Providers.SqlServer/OrcaCore.Providers.SqlServer.csproj",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagNodeStateV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunBindingV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunCheckpointV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunGraphV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunNodeChangeV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunNodeStateV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunNodeV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunRecordKindV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunRecordV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunSnapshotV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStartKeyV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateReducer.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunStateV1.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunValidation.cs",
            "src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunValueV1.cs",
            "src/OrcaCore.Runtime.Protocol/Serialization/DagRunRecordCodecV1.cs",
        }, "the approved Task 2.1 checkpoint, not subsequent work, is exactly the no-new-pump data-plane target");
    }

    internal static void ProjectTask21RegistryExtension(JsonObject previous, JsonObject current)
    {
        // The DAG facts above validate the exact new candidate and the actual Git-bound
        // fingerprint approval. Older independent change guards still compare every
        // other registry value; they must not mistake this reviewed extension for drift
        // in their own historical approval records.
        current.Remove("dagRunProtocolProviderErrataCandidate");
        current.Remove("dagRunTask21Approval");
        current.Remove("dagRunTask22Candidate");
        var old = previous["dagRunFingerprintContractAmendment"]!.AsObject();
        var actual = current["dagRunFingerprintContractAmendment"]!.AsObject();
        actual["stage"] = old["stage"]?.DeepClone();
        actual["approval"] = old["approval"]?.DeepClone();
    }

    internal static void ValidateProtocolProviderApproval(string root, JsonElement record)
    {
        record.EnumerateObject().Select(p => p.Name).Should().Equal("stage", "sourceTask", "approval");
        record.GetProperty("stage").GetString().Should().Be("Approved");
        record.GetProperty("sourceTask").GetString().Should().Be("2.1");
        var evidence = record.GetProperty("approval").Deserialize<TransitionEvidence>(JsonOptions)!;
        evidence.Should().Be(new TransitionEvidence(
            "f62b0aafd8beeb69aa28efaba0f25413c4970b3b",
            "0e5300632b9804f096ac45d119a602b5b9f5b9c7",
            "602844547539e0e5908d250c2a0d9560fc4b25dc",
            "docs/review/developer-facing-interface-section-08-task-8-4-dag-run-task-2-1-protocol-provider-independent-review-verdict-2026-10-29.md",
            "c971876e87d871f5fce5b48bc685a918f7d2e1dd8b6dd81869068c4bf9d5584b"));
        Git(root, "rev-list", "--parents", "-n", "1", evidence.CheckpointCommit).Trim().Should()
            .Be(evidence.CheckpointCommit + " 0a8e375fbcf5005a2a2f491cf24dfbbd9d64c580");
        ValidateReviewEvidence(root, evidence);
    }

    internal static void ValidateReviewEvidence(string root, TransitionEvidence evidence)
    {
        Git(root, "rev-parse", $"{evidence.CheckpointCommit}^{{tree}}").Trim().Should().Be(evidence.CheckpointTree);
        Git(root, "rev-list", "--parents", "-n", "1", evidence.EvidenceCommit).Trim()
            .Should().Be($"{evidence.EvidenceCommit} {evidence.CheckpointCommit}",
                "approval evidence must be a single-parent direct child, not any later commit containing the verdict");
        Git(root, "diff-tree", "--no-commit-id", "--name-only", "--diff-filter=A", "-r", evidence.EvidenceCommit)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Contain(evidence.VerdictPath);
        Git(root, "merge-base", "--is-ancestor", evidence.EvidenceCommit, "HEAD");
        var verdict = Normalize(File.ReadAllText(Path.Combine(root, evidence.VerdictPath)));
        Hash(verdict).Should().Be(evidence.VerdictSha256);
        Normalize(Git(root, "show", $"{evidence.EvidenceCommit}:{evidence.VerdictPath}"))
            .Should().Be(verdict, "the evidence commit must actually contain the registered immutable bytes");
        verdict.Split('\n').Count(line => line.StartsWith("**Verdict:**", StringComparison.Ordinal)).Should().Be(1);
        verdict.TrimEnd().Should().EndWith("**Verdict:** **APPROVE**");
    }

    [Fact]
    public void StreamIdentity_UsesOnlyTheSevenApprovedApiAdditions()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        const string path = "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/OrcaCore.api.txt";
        var before = Normalize(Git(root, "show", $"{BaseCommit}:{path}"));
        Hash(before).Should().Be("ef13f660beecb09c88c0d22b09abae7b69332158d8fcea4b7da69ad5e0a32678");
        var after = Normalize(Git(root, "show", "10aec46e4a1f2f0771f6a5418b4dc6ef3ff3b5fd:" + path));
        Hash(after).Should().Be(ApprovedOrcaCoreApiSha256);
        var current = EphemeralFailureSettlementSourceReview.PriorApi(Normalize(File.ReadAllText(Path.Combine(root, path))));
        Hash(current).Should().Be("4a2e0af3420a8126f1a943a1510f8009b5da9371276a3a98e1e03092da432d3a");
        Hash(EphemeralFailureSettlementSourceReview.PriorApi(PublicApiBaseline.CaptureCurrent()["OrcaCore"])).Should().Be("4a2e0af3420a8126f1a943a1510f8009b5da9371276a3a98e1e03092da432d3a");
        // Normalize only the exact separately approved throttle-parameter annotation.
        // Both complete current/source hashes above remain pinned; the prior metadata API is exact too.
        var metadataApi = current.Replace("  method public static For<TStep>([System.Private.CoreLib]System.Int32 maxConcurrency) -> [OrcaCore]OrcaCore.Hosting.StepExecutionThrottle! where [TStep : attributes [[System.Private.CoreLib]System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute(8192), [System.Private.CoreLib]System.Runtime.CompilerServices.NullableAttribute(2)]]",
            "  method public static For<TStep>([System.Private.CoreLib]System.Int32 maxConcurrency) -> [OrcaCore]OrcaCore.Hosting.StepExecutionThrottle! where [TStep : attributes [[System.Private.CoreLib]System.Runtime.CompilerServices.NullableAttribute(2)]]", StringComparison.Ordinal);
        Hash(metadataApi).Should().Be("7de9a01886614526379247fe5cbeba8b3d102366e7037c432c542f2b8600c68a");
        ApiKeys(after).Except(ApiKeys(metadataApi)).Should().BeEmpty();
        ApiKeys(metadataApi).Except(ApiKeys(after)).Should().HaveCount(6,
            "only the approved metadata API plus exact product-factory catalogue extend the DAG-era baseline");
        var oldLines = ApiKeys(before);
        var newLines = ApiKeys(after);
        oldLines.Except(newLines).Should().BeEmpty("existing signatures and nullability metadata must stay exact");
        newLines.Except(oldLines).Should().HaveCount(7);
    }

    private static void ValidateApprovedFingerprintAmendment(string root, JsonElement registry)
    {
        var amendment = registry.GetProperty("dagRunFingerprintContractAmendment");
        Hash(JsonSerializer.Serialize(amendment)).Should().Be(FingerprintAmendmentRegistrySha256,
            "the proposed fingerprint addendum and exact artifacts must remain source-pinned, not routine fixture data");
        amendment.GetProperty("stage").GetString().Should().Be("Approved");
        ValidateReviewEvidence(root, amendment.GetProperty("approval").Deserialize<TransitionEvidence>(JsonOptions)!);
        var original = amendment.GetProperty("amendedContract");
        ValidateReviewEvidence(root, original.Deserialize<TransitionEvidence>(JsonOptions)!);
        foreach (var pair in new[] { ("contractPath", "contractSha256"), ("apiCatalogPath", "apiCatalogSha256") })
            Hash(Normalize(File.ReadAllText(Path.Combine(root, original.GetProperty(pair.Item1).GetString()!))))
                .Should().Be(original.GetProperty(pair.Item2).GetString(), "the approved RC-3 packet is immutable history");
        foreach (var artifact in amendment.GetProperty("artifacts").EnumerateArray())
            Hash(Normalize(File.ReadAllText(Path.Combine(root, artifact.GetProperty("path").GetString()!))))
                .Should().Be(artifact.GetProperty("sha256").GetString(), "the proposed amendment artifact must stay byte-exact after freeze clearance");
        const string artifacts = "openspec/changes/admit-durable-dag-run-progression/artifacts/";
        var oldSignatures = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-1-1-standalone-signatures-rc-3-remediation-2026-10-05.cs")));
        var newSignatures = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-fingerprint-amendment-signatures-2026-10-14.cs")));
        newSignatures.Should().Be(oldSignatures
            .Replace("byte[] Bytes, PayloadFingerprint Fingerprint);", "byte[] Bytes, string Fingerprint);", StringComparison.Ordinal)
            .Replace("DefinitionFingerprint Fingerprint);", "string Fingerprint);", StringComparison.Ordinal),
            "only the two storage-record parameter types change; the typed child receipt and other seams do not");
        var before = Normalize(File.ReadAllText(Path.Combine(root, original.GetProperty("apiCatalogPath").GetString()!)));
        var after = Normalize(File.ReadAllText(Path.Combine(root, artifacts + "task-2-1-exact-api-additions-fingerprint-amendment-2026-10-14.md")));
        var oldKeys = CatalogApiKeys(before);
        var newKeys = CatalogApiKeys(after);
        oldKeys.Except(newKeys).Should().HaveCount(6);
        newKeys.Except(oldKeys).Should().HaveCount(6);
        newKeys.Should().BeEquivalentTo(CatalogApiKeys(before
            .Replace("[OrcaCore]OrcaCore.DefinitionFingerprint! Fingerprint", "[System.Private.CoreLib]System.String! Fingerprint", StringComparison.Ordinal)
            .Replace("[OrcaCore]OrcaCore.PayloadFingerprint! Fingerprint", "[System.Private.CoreLib]System.String! Fingerprint", StringComparison.Ordinal)),
            "no seventh API key or direct provider-port signature may change in this contract refinement");
        var baseCommit = amendment.GetProperty("baseCommit").GetString()!;
        // The fingerprint contract is now independently checkpointed and evidenced.
        // Later reviewed checkpoints cannot rewrite the historical Task 2.1
        // scope, public API baselines, or approved deltas.
        Git(root, "diff", "--name-only", baseCommit, "f62b0aafd8beeb69aa28efaba0f25413c4970b3b", "--",
            "src/OrcaCore.Dag", "src/OrcaCore.Dag.Hosting",
            "openspec/changes/admit-durable-dag-run-progression/specs",
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/OrcaCore.Dag.api.txt",
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/OrcaCore.Dag.Hosting.api.txt")
            .Should().BeEmpty("Task 2.1 does not authorize Dag or Hosting source, their public APIs, or a delta change");
        // Exact independently approved append-only layers; this grants no DAG source or broad canonical exemption.
        var layers = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["developer-facing-surface"] = ["add-ephemeral-terminal-retention", "add-ephemeral-host-shutdown", "support-ephemeral-native-aot"],
            ["management-and-querying"] = ["add-ephemeral-terminal-retention", "add-ephemeral-host-shutdown"],
            ["quality-and-verification"] = ["assess-ephemeral-native-aot", "support-ephemeral-native-aot"],
            ["structured-fiber-execution"] = ["support-ephemeral-native-aot"],
            ["workflow-contracts"] = ["support-ephemeral-native-aot"]
        };
        Git(root, "diff", "--name-only", baseCommit, DagFacadeApprovedHistory.Merge, "--", "openspec/specs")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal(
                layers.Keys.Append("repository-foundation").Select(cap => "openspec/specs/" + cap + "/spec.md").Order(StringComparer.Ordinal));
        // The only new capability changed by this exact source-pinned candidate.
        DagFacadeApprovedHistory.PriorDocument(root, "openspec/specs/repository-foundation/spec.md")
            .Should().Be(Normalize(Git(root, "show", baseCommit + ":openspec/specs/repository-foundation/spec.md")));
        foreach (var (capability, changes) in layers)
        {
            var path = "openspec/specs/" + capability + "/spec.md";
            var expected = Normalize(Git(root, "show", $"{baseCommit}:{path}")).TrimEnd('\n') + "\n";
            foreach (var change in changes)
            {
                var delta = Normalize(OpenSpec24History.ReadAllText(Path.Combine(
                    OpenSpecCorpusGuards.ResolveChangeRecord(root, change), "specs", capability, "spec.md")));
                delta.Should().StartWith("## ADDED Requirements\n\n");
                expected += "\n" + delta["## ADDED Requirements\n\n".Length..].TrimEnd('\n') + "\n";
            }
            EphemeralFailureSettlementReviewHistory.CanonicalBefore(root, path).Should().Be(expected,
                "only the exact reviewed layers extend this canonical target; native-support guards pin its Git-approved deltas");
        }
        Git(root, "diff", "--name-only", baseCommit, DagFacadeApprovedHistory.Merge, "--",
            "src/OrcaCore.Dag", "src/OrcaCore.Dag.Hosting", "openspec/changes/admit-durable-dag-run-progression/specs",
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/OrcaCore.Dag.api.txt",
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1/OrcaCore.Dag.Hosting.api.txt")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Except(DagPumpSliceGuards.Task23CandidatePaths(root), StringComparer.Ordinal)
            .Except(DagFacadeApprovedHistory.PublicApiPaths(root), StringComparer.Ordinal).Should().BeEmpty(
                "historical scope is bound to the reviewed merge, not future source or API changes");
    }

    private static HashSet<string> CatalogApiKeys(string text)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match block in Regex.Matches(text, @"```text\n([\s\S]*?)\n```"))
            result.UnionWith(ApiKeys(block.Groups[1].Value));
        return result;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static HashSet<string> ApiKeys(string text)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var type = "";
        foreach (var line in text.Split('\n'))
        {
            if (line.StartsWith("type ", StringComparison.Ordinal)) type = line;
            if (type.Length != 0 && line.Length != 0) keys.Add(type + "\t" + line);
        }
        return keys;
    }

    private static JsonDocument ReadFixture(string root, string name) => JsonDocument.Parse(File.ReadAllText(
        Path.Combine(root, "tests", "OrcaCore.DeveloperSurface.Guards", "Fixtures", name)));

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string ContentRecord(IEnumerable<CanonicalFile> files) =>
        string.Concat(files.Select(row => $"{row.Path}\t{row.Bytes}\t{row.Sha256}\n"));

    private static CanonicalFile Content(string path, string text) => new(path, Encoding.UTF8.GetByteCount(text), Hash(text));

    private static void RequireSameInventory(CanonicalFile[] expected, CanonicalFile[] actual)
    {
        if (expected.SequenceEqual(actual)) return;
        var paths = expected.Except(actual).Concat(actual.Except(expected)).Select(row => row.Path).Distinct();
        throw new InvalidDataException("Canonical content drift: " + string.Join(", ", paths));
    }

    private static string Git(string root, params string[] arguments)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not run Git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Review evidence Git query exceeded 30 seconds.");
        }
        if (process.ExitCode != 0) throw new InvalidDataException(error.GetAwaiter().GetResult());
        return output.GetAwaiter().GetResult();
    }

    private sealed record CanonicalFile(string Path, int Bytes, string Sha256);
    internal sealed record TransitionEvidence(string CheckpointCommit, string CheckpointTree, string EvidenceCommit,
        string VerdictPath, string VerdictSha256);
}
