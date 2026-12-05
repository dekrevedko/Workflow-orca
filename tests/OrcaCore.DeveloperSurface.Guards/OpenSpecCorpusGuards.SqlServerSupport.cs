using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string SqlSupportChange = "scope-sqlserver-provider-support";
    private const string SqlSupportContract = "openspec/changes/" + SqlSupportChange + "/artifacts/contract.json";
    private const string SqlSupportStage = "Complete";
    private const string SqlSupportProposal = "764cee80fc9e6bb896f580d33f60bc7d9f504c70";
    private const string SqlSupportApproval = "openspec/changes/" + SqlSupportChange + "/artifacts/contract-approval.md";
    private const string SqlSupportApprovalHash = "8afb96fdb71648f774a3f0796f26732c66bffad7ce5598de52f8b3a0b2d9099a";
    private const string SqlSupportHash = "9babd744d2f156a0c3154e950154039f66284d0e836d1975e3ea242997c391d2";
    private static bool SqlSupportSynchronized => SqlSupportStage != "Proposed";

    private static JsonElement ReadSqlSupportContract(string root)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, SqlSupportContract)));
        Sha256(text).Should().Be(SqlSupportHash);
        using var contract = JsonDocument.Parse(text);
        return contract.RootElement.Clone();
    }

    private static void ProjectSqlSupportRegistry(JsonObject registry)
    {
        var row = registry["sqlServerSupport"]!.AsObject();
        row.Count.Should().Be(8);
        row["reviewedCheckpoint"]!.GetValue<string>().Should().Be(SqlSupportProposal);
        row["verdictPath"]!.GetValue<string>().Should().Be(SqlSupportApproval);
        row["verdictSha256"]!.GetValue<string>().Should().Be(SqlSupportApprovalHash);
        row["change"]!.GetValue<string>().Should().Be(SqlSupportChange);
        row["contract"]!.GetValue<string>().Should().Be(SqlSupportContract);
        row["stage"]!.GetValue<string>().Should().Be(SqlSupportStage);
        row["reviewTask"]!.GetValue<string>().Should().Be("1.1");
        row["canonicalSyncTask"]!.GetValue<string>().Should().Be("1.2");
        registry.Remove("sqlServerSupport");
    }

    private static HashSet<string> ValidateSqlSupport(string root, List<DeltaRequirement> active, JsonElement contract)
    {
        DagFacadeApprovedHistory.TextAt(root, SqlSupportProposal, SqlSupportContract)
            .Should().Be(NormalizeLineEndings(File.ReadAllText(Path.Combine(root, SqlSupportContract))));
        RunGit(root, "merge-base", "--is-ancestor", SqlSupportProposal, "HEAD").ExitCode.Should().Be(0);
        var approval = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, SqlSupportApproval)));
        Sha256(approval).Should().Be(SqlSupportApprovalHash);
        approval.Split('\n').Should().Contain("Verdict: ACCEPT").And.Contain($"Reviewed proposal checkpoint: `{SqlSupportProposal}`");
        var state = SqlSupportSynchronized ? CompleteTaskState : OpenTaskState;
        ValidateTaskReference(root, new(SqlSupportChange, "1.1", state));
        ValidateTaskReference(root, new(SqlSupportChange, "1.2", state));
        ValidateTaskReference(root, new(SqlSupportChange, "2.1", state));
        return ValidateAmendmentOwners(root, active, contract, SqlSupportChange, SqlSupportSynchronized,
            (path, text) => BeforeSupportGuideUpdates(root, path, BeforeAddressedWake(root, path, BeforeSqlContinuationIntegration(root, path, text, false))));
    }

    // The two approved changes commute; validate both entire parent paths before
    // projecting either. This is an exact integration pin, not an edit exemption.
    internal static string BeforeSqlContinuationIntegration(string root, string path, string current, bool removeSql)
    {
        current = BeforeDurableMetadata(root, path, current);
        var combinedHash = path switch
        {
            "docs/specs/12-acceptance-criteria.md" => "0bda32ee26c40eb7a31240562d4b3d2c06d994e9e2089d09fb37fcdad05d0e93",
            "docs/specs/17-selected-mode-capability-matrix.md" => "ba4f73f27bc048b14684827e3b6447c6cbdb0f23747d4e125d06ac8e3153f372",
            _ => null
        };
        if (combinedHash is null || Sha256(current) != combinedHash) return current;
        var continuationParent = DagFacadeApprovedHistory.TextAt(root, "9dbc68c6", path);
        var sqlParent = DagFacadeApprovedHistory.TextAt(root, "ed1caad9de2a0af3f74abbedd7661f8d9c0f6671", path);
        var sql = ReadSqlSupportContract(root).GetProperty("documents").EnumerateArray()
            .Single(row => row.GetProperty("path").GetString() == path);
        ApplyAmendmentDocumentEdits(continuationParent, sql).Should().Be(current);
        var continuation = ReadContinuationAmendment(root).GetProperty("edits").EnumerateArray()
            .Single(row => row.GetProperty("path").GetString() == path);
        var combined = sqlParent;
        foreach (var edit in continuation.GetProperty("replacements").EnumerateArray())
        {
            var before = edit.GetProperty("before").GetString()!;
            combined.Split(before, StringSplitOptions.None).Should().HaveCount(2);
            combined = combined.Replace(before, edit.GetProperty("after").GetString()!, StringComparison.Ordinal);
        }
        combined += continuation.GetProperty("append").GetString();
        combined.Should().Be(current);
        return removeSql ? continuationParent : sqlParent;
    }

    private static string BeforeSupportGuideUpdates(string root, string path, string current)
    {
        current = BeforeV1ReleaseStatus(root, path, current);
        if (path == "docs/packages.md")
        {
            Sha256(current).Should().Be("6ffe6bd0b5eafc879fddc313bbea6b1003d7acffcf9061cea22f64ddf0749e8a",
                "only the reviewed description of the packed companion and DAG checks may be projected");
            return DagFacadeApprovedHistory.TextAt(root, "057ec062959c2a7f4703a3ae16138f821836abf1", path);
        }
        if (path != "docs/production-readiness.md") return current;
        current = BeforeNativeCompanionQualificationGuide(root, path, current);
        Sha256(current).Should().Be("8d3f63834558acf79be67acf2bd1fb50c54d819efbfdcb4a1f707be60e60c526",
            "only the reviewed correction to the readiness guide's completion waits may be projected");
        return DagFacadeApprovedHistory.TextAt(root, "ed1caad9de2a0af3f74abbedd7661f8d9c0f6671", path);
    }

    private static string BeforeNativeCompanionQualificationGuide(string root, string path, string current)
    {
        if (path == "docs/production-readiness.md")
        {
            const string status = """
                checkpointed. The public DAG run facade (task 8.6) has landed on `master`. The candidate ledger
                records the reviewed runtime view (8.3) and verified DAG node admission across restart (8.7).
                The durable child protocol and full DAG progression closeout remain tracked under 8.4 and 8.5.
                """;
            const string bridgeStatus = """
                checkpointed. The public DAG run facade (task 8.6) has landed on `master`. The candidate ledger
                binds the compiled durable child protocol (8.4) and runtime progression (8.5) to their evidence.
                The full provider and scheduler qualification remains under DAG progression Task 3.1.
                """;
            const string prior = """
                checkpointed. The public DAG run facade (task 8.6) has landed on `master`. The task ledger still
                tracks runtime progression and host concurrency work under 8.5 and 8.7.
                """;
            const string qualifiedStatus = """
                checkpointed. The public DAG run facade (task 8.6) has landed on `master`. The local
                qualification candidate covers all 34 Section 8.10 criteria and the DAG progression contract,
                including PostgreSQL and experimental SQL Server restart and cancellation cases.
                [DAG qualification](../openspec/changes/admit-durable-dag-run-progression/artifacts/task-3-1-final-qualification.md)
                """;
            const string qualifiedCluster = "EKS authentication has a separate deployment qualification scope.";
            const string priorCluster = "EKS authentication and the full Section 8 acceptance\ncatalog have separate qualification scope.";
            current.Split(qualifiedStatus, StringSplitOptions.None).Should().HaveCount(2);
            current.Split(qualifiedCluster, StringSplitOptions.None).Should().HaveCount(2);
            current = current.Replace(qualifiedStatus, bridgeStatus, StringComparison.Ordinal)
                .Replace(qualifiedCluster, priorCluster, StringComparison.Ordinal);
            current.Split(bridgeStatus, StringSplitOptions.None).Should().HaveCount(2);
            current = current.Replace(bridgeStatus, status, StringComparison.Ordinal);
            current.Split(status, StringSplitOptions.None).Should().HaveCount(2);
            current = current.Replace(status, prior, StringComparison.Ordinal);
        }
        var reviewedHash = path switch
        {
            "docs/production-readiness.md" => "3a7094a255a6e822fdbb799caabe1b06b917e1243eb8c16569745ef1cbe04e77",
            "docs/eks-scheduler-handoff.md" => "85466a2d637c17191c8223ad953f223df397ffb83cfb8195b34a66980193d999",
            _ => throw new ArgumentOutOfRangeException(nameof(path))
        };
        Sha256(current).Should().Be(reviewedHash, "the candidate qualification guide must match the reviewed text");
        return DagFacadeApprovedHistory.TextAt(root, "057ec062959c2a7f4703a3ae16138f821836abf1", path);
    }

    internal static string BeforeSqlSupport(string root, string path, string current)
    {
        if (!SqlSupportSynchronized) return current;
        current = BeforeSqlContinuationIntegration(root, path, BeforeSupportGuideUpdates(root, path, current), false);
        var contract = ReadSqlSupportContract(root);
        var row = contract.GetProperty("documents").EnumerateArray().SingleOrDefault(item => item.GetProperty("path").GetString() == path);
        if (row.ValueKind != JsonValueKind.Undefined)
            return ProjectAmendmentDocument(root, path, current, contract, row, true);
        return BeforeAmendmentCanonicalFile(root, path, current, contract, contract.GetProperty("base").GetString()!);
    }
}
