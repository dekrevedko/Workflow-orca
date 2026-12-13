using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string DurableStateQueryChange = "define-durable-state-unavailability";
    private const string DurableStateQueryProposal = "84ff0ac3de66db26c6d158ae92cdf68f2eb8bdf3";
    private const string DurableStateQueryCanonical = "openspec/specs/management-and-querying/spec.md";
    private const string DurableStateQueryRequirement = "Durable state reads distinguish checkpoint absence";

    private static readonly Dictionary<string, string> DurableStateQueryDeclarations = new(StringComparer.Ordinal)
    {
        [DurableStateQueryCanonical] = "fe6e4e89c1d45b4f7c13ceaccd61ba731d84874c056ed3970cab765e125c5500",
        ["docs/specs/09-requirements-management-operations.md"] = "7736af7cff9ced456fd4f59c419b4bebbd3cd139a0f6358d25ac2fbbf9c1d604",
        ["docs/specs/12-acceptance-criteria.md"] = "81aae4bbe34ae8d0d23b4f78c775e752d84769bbe67a68b461dec875c5a92dc0",
        ["docs/specs/17-selected-mode-capability-matrix.md"] = "4fabc27d5577d476471a1b49b65a6279057a35012f1b19ca99d0b239113ed833",
        ["docs/prerelease-notes.md"] = "404b9d216a2f61838816763c56199f9f10a93897c02d10a471d8af87236245aa"
    };

    private static string BeforeDurableStateQuerySynchronization(string root, string path, string current)
    {
        current = BeforeDagCoveragePrereleaseNotes(root, path, current);
        current = BeforeV1ReleaseStatus(root, path, current);
        return DurableStateQueryDeclarations.TryGetValue(path, out var expected) && Sha256(current) == expected
            ? DagFacadeApprovedHistory.TextAt(root, DurableStateQueryProposal, path)
            : current;
    }

    private static string BeforeDurableStateQueryApi(string current)
    {
        const string addedType = """
            type public sealed class OrcaCore.WorkflowStateUnavailableException : [OrcaCore]OrcaCore.OrcaCoreException~ attributes [[System.Private.CoreLib]System.Runtime.CompilerServices.NullableAttribute(0)]
              property [OrcaCore]OrcaCore.InstanceId! InstanceId { get:public }
            """ + "\n";
        return current.Replace(addedType, string.Empty, StringComparison.Ordinal);
    }

    private static void ValidateDurableStateQuerySynchronization(string root)
    {
        const string changePath = "openspec/changes/" + DurableStateQueryChange + "/";
        const string delta = changePath + "specs/management-and-querying/spec.md";
        const string header = "## ADDED Requirements\n\n";
        RunGit(root, "merge-base", "--is-ancestor", DurableStateQueryProposal, "HEAD").ExitCode.Should().Be(0);
        var approval = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, changePath + "artifacts/contract-approval.md")));
        Sha256(approval).Should().Be("faa1d56a84ded6b71399b3b5aedd356b858b6ba2a4f6b6acc5ab87899101531f");
        approval.Should().Contain(DurableStateQueryProposal).And.Contain("Verdict: APPROVE");
        ValidateTaskReference(root, new(DurableStateQueryChange, "1.1", CompleteTaskState));
        ValidateTaskReference(root, new(DurableStateQueryChange, "1.2", CompleteTaskState));

        var approved = DagFacadeApprovedHistory.TextAt(root, DurableStateQueryProposal, delta);
        approved.Should().StartWith(header);
        NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, delta))).Should().Be(approved);
        foreach (var (path, expected) in DurableStateQueryDeclarations)
        {
            var current = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path)));
            Sha256(BeforeV1ReleaseStatus(root, path,
                BeforeDagCoveragePrereleaseNotes(root, path, current, requireCurrent: true)))
                .Should().Be(expected, "the reviewed durable state-query declaration at {0}", path);
        }

        var prior = DagFacadeApprovedHistory.TextAt(root, DurableStateQueryProposal, DurableStateQueryCanonical);
        NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, DurableStateQueryCanonical)))
            .Should().Be(prior + "\n" + approved[header.Length..]);
    }
}
