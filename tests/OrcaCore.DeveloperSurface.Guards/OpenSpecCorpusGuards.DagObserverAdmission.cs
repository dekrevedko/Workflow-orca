using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string DagObserverChange = "bound-dag-observer-admission";
    private const string DagObserverProposal = "ba1d27d3fb90d784ff70aafe4694946f2c898bb2";
    private const string DagObserverArtifacts = "openspec/changes/" + DagObserverChange + "/artifacts/";
    private const string DagObserverDocumentsHash = "c0e3c9a8d72e4c290a08553c57ee7aa2d0a37d6039419aa9ed9f0b15c7a8109a";
    private const string ReshapeOwner = "reshape-developer-facing-interfaces";
    private const string FacadeOwner = "admit-dag-public-handle-seam";
    private const string CompletionWaitHeading = "Completion waits are notification-driven and race-free";
    private const string DagTerminalHeading = "DAG terminal waiting is notification-driven";

    private static readonly (string Capability, string Heading, string[] Predecessors)[] DagObserverOwners =
    [
        ("developer-facing-surface", CompletionWaitHeading,
            [ReshapeOwner, "expose-ephemeral-failures-and-settlement", FacadeOwner, ObservationChange]),
        ("management-and-querying", DagTerminalHeading, [ReshapeOwner, FacadeOwner, ObservationChange]),
        ("quality-and-verification", CompletionWaitHeading, [ReshapeOwner, ObservationChange]),
        ("durable-runtime", "Durable DAG progression is runtime owned", [ReshapeOwner, "admit-durable-dag-run-progression"]),
        ("durable-persistence-and-outbox", "DAG observer admission is bounded per run", []),
        ("quality-and-verification", "DAG observer bounds have executable qualification", [])
    ];

    private static Dictionary<string, string> ReadDagObserverDocuments(string root)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, DagObserverArtifacts, "synchronization.json")));
        Sha256(text).Should().Be(DagObserverDocumentsHash);
        using var document = JsonDocument.Parse(text);
        document.RootElement.GetProperty("base").GetString().Should().Be(DagObserverProposal);
        return document.RootElement.GetProperty("documents").EnumerateArray().ToDictionary(
            row => row.GetProperty("path").GetString()!, row => row.GetProperty("synchronizedSha256").GetString()!,
            StringComparer.Ordinal);
    }

    private static string BeforeDagCancellationSynchronization(string root, string path, string current)
    {
        current = BeforeDurableStateQuerySynchronization(root, path, current);
        if (path != AddressedWakeCanonical || Sha256(current) !=
            "be467e4d08b910d19cc3186b5fd17998374b3f97b5dab1e0378d42886aec77ea") return current;

        // Historical checks accept only the exact addition reviewed with PR #67.
        const string revision = "36ac1c661f54930e6cb35d0ac0cb7ed81c0357a3";
        const string header = "## ADDED Requirements\n\n";
        var delta = DagFacadeApprovedHistory.TextAt(root, revision,
            "openspec/changes/verify-dag-execution-contract/specs/durable-persistence-and-outbox/spec.md");
        delta.Should().StartWith(header);
        var prior = DagFacadeApprovedHistory.TextAt(root, revision, path);
        current.Should().Be(prior + "\n" + delta[header.Length..]);
        return prior;
    }

    internal static string BeforeDagObserverSynchronization(string root, string path, string current)
    {
        // Some historical callers supply live numbered text or the current source map, others supply an earlier projection.
        if ((path.StartsWith("docs/specs/", StringComparison.Ordinal) || path == "docs/normative-source-map.md") &&
            current == NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))))
            current = OpenSpec24History.BeforeOwnership(path, current);
        current = BeforeDagCancellationSynchronization(root, path, current);
        if (!path.StartsWith("docs/specs/", StringComparison.Ordinal) &&
            !path.StartsWith("openspec/specs/", StringComparison.Ordinal) &&
            path != "docs/implementation/01-solution-architecture.md") return current;
        // Older guards can pass an already projected buffer. Only invert this change's exact successor.
        return ReadDagObserverDocuments(root).TryGetValue(path, out var hash) && Sha256(current) == hash
            ? DagFacadeApprovedHistory.TextAt(root, DagObserverProposal, path) : current;
    }

    private static void ProjectDagObserverRegistry(JsonObject current)
    {
        Sha256(current["boundedDagObserverAdmission"]!.ToJsonString()).Should()
            .Be("894d47aa99382659b35f32b61908315c4d858b2a1ff5919f5ce3c8a35df48b41");
        current.Remove("boundedDagObserverAdmission");
    }

    private static HashSet<string> ValidateDagObserverOwners(string root, List<DeltaRequirement> active)
    {
        RunGit(root, "merge-base", "--is-ancestor", DagObserverProposal, "HEAD").ExitCode.Should().Be(0);
        var approval = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, DagObserverArtifacts, "contract-approval.md")));
        Sha256(approval).Should().Be("e550e6834d11db91b101fc2e1631a59a4045fefa32d1eed9999c49dfc8e41c72");
        ValidateTaskReference(root, new(DagObserverChange, "1.1", CompleteTaskState));
        ValidateTaskReference(root, new(DagObserverChange, "1.2", CompleteTaskState));

        foreach (var (path, expected) in ReadDagObserverDocuments(root))
        {
            var current = NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path)));
            Sha256(BeforeDagCancellationSynchronization(root, path, current)).Should()
                .Be(expected, "the exact synchronized DAG observer declaration at {0}", path);
        }
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (capability, heading, predecessors) in DagObserverOwners)
        {
            ValidateResolvedPostGateOwnerChain(root, active, capability, heading, [.. predecessors, DagObserverChange]);
            var path = $"openspec/changes/{DagObserverChange}/specs/{capability}/spec.md";
            var proposal = DagFacadeApprovedHistory.TextAt(root, DagObserverProposal, path);
            NormalizeLineEndings(OpenSpec24History.ReadAllText(Path.Combine(root, path))).Should().Be(proposal);
            var approved = ReadRequirementBlocks(proposal.Split('\n'), path, true).Single(block => block.Requirement == heading);
            approved.Operation.Should().Be(predecessors.Length == 0 ? RequirementOperation.Added : RequirementOperation.Modified);
            keys.Add($"{capability}\0{heading}").Should().BeTrue();
        }
        active.Count(requirement => requirement.Change == DagObserverChange).Should().Be(keys.Count);
        return keys;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> PriorDagObserverCanonical(
        string root, IReadOnlyDictionary<string, IReadOnlyDictionary<string, CanonicalRequirement>> current)
    {
        var prior = current.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var group in DagObserverOwners.GroupBy(owner => owner.Capability, StringComparer.Ordinal))
        {
            var capability = group.Key;
            var path = $"openspec/specs/{capability}/spec.md";
            var before = DagFacadeApprovedHistory.TextAt(root, DagObserverProposal, path);
            var oldBlocks = ReadRequirementBlocks(before.Split('\n'), path, false).ToDictionary(block => block.Requirement);
            var restored = new Dictionary<string, CanonicalRequirement>(current[capability], StringComparer.Ordinal);
            foreach (var (_, heading, predecessors) in group)
            {
                var approved = ReadResolvedPostGateOwner(root, DagObserverChange, capability, heading);
                restored[heading].Block.Should().Be(approved.Block);
                if (predecessors.Length == 0)
                {
                    oldBlocks.ContainsKey(heading).Should().BeFalse();
                    restored.Remove(heading).Should().BeTrue();
                }
                else
                {
                    var predecessor = ReadResolvedPostGateOwner(root, predecessors[^1], capability, heading);
                    oldBlocks[heading].Block.Should().Be(predecessor.Block);
                    restored[heading] = new(heading, predecessor.Block);
                }
            }
            prior[capability] = restored;
        }
        return prior;
    }
}
