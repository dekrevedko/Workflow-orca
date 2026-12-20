using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private static bool IsTypedEventChange(string change) => change is
        "version-workflow-and-event-contracts" or
        "select-compatible-workflow-workers" or
        "support-typed-event-subscriptions" or
        "manage-workflow-dead-letters";

    private static HashSet<string> ValidateTypedEventOwners(
        string root, IReadOnlyCollection<DeltaRequirement> all)
    {
        OpenSpec24History.VerifyTypedEventAmendments();
        var successors = new HashSet<string>(StringComparer.Ordinal);
        var changes = all.Where(item => IsTypedEventChange(item.Change)).ToArray();
        changes.Should().HaveCount(27);
        changes.Count(item => item.Change == "manage-workflow-dead-letters").Should().Be(8);
        foreach (var delta in changes)
        {
            var path = $"openspec/specs/{delta.Capability}/spec.md";
            var live = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
            var prior = OpenSpec24History.BeforeTypedEvents(path, live);
            var previous = ReadRequirementBlocks(prior.Split('\n'), path, false)
                .SingleOrDefault(item => item.Requirement == delta.Requirement);
            delta.Operation.Should().Be(previous is null
                ? RequirementOperation.Added : RequirementOperation.Modified);
            if (previous is not null)
                previous.Block.Should().NotBe(delta.Block);

            var owners = all.Where(item => item.Capability == delta.Capability &&
                item.Requirement == delta.Requirement).ToArray();
            if (owners.Length == 1) continue;
            var priorOwners = owners.Where(item => !IsTypedEventChange(item.Change))
                .Select(item => item.Change).Order(StringComparer.Ordinal).ToArray();
            owners.Count(item => IsTypedEventChange(item.Change)).Should().Be(1);
            if (delta.Change == "manage-workflow-dead-letters" &&
                delta.Capability == "durable-persistence-and-outbox" &&
                delta.Requirement == "Outbox delivery is adapter-driven and at-least-once")
                priorOwners.Should().Equal("admit-durable-dag-run-progression", "reshape-developer-facing-interfaces");
            else
                priorOwners.Should().Equal("reshape-developer-facing-interfaces");
            delta.Operation.Should().Be(RequirementOperation.Modified);
            successors.Add($"{delta.Capability}\0{delta.Requirement}").Should().BeTrue();
        }
        successors.Should().HaveCount(8);
        return successors;
    }
}
