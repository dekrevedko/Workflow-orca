using AwesomeAssertions;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using Xunit;

namespace OrcaCore.Core.Tests.Compilation;

public sealed class NestedGraphTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("AC", "AC-206")]
    public void RootOnlyNodesAreRejectedInsideConditionals(bool durable)
    {
        var authoring = ManualDefinition(durable ? WorkflowExecutionMode.Durable : WorkflowExecutionMode.Ephemeral);
        var nested = new List<SelectedAuthoringNode<TestState>>
        {
            new SelectedWhileAuthoringNode<TestState>(
                _ => false,
                [new SelectedDelayAuthoringNode<TestState>(TimeSpan.FromMilliseconds(1))]),
            new SelectedStructuredScopeAuthoringNode<TestState>(
                "Parallel",
                typeof(string),
                [new StructuredBranchAuthoring(
                    "branch",
                    typeof(BranchState),
                    (ReadOnlyParentSnapshot<TestState> _) => new BranchState(),
                    [new BranchReturnAuthoringInstruction(
                        typeof(string),
                        (ReadOnlyBranchSnapshot<BranchState> _) => "done")])],
                (ReadOnlyParentSnapshot<TestState> parent,
                    IReadOnlyList<global::OrcaCore.Core.Building.BranchResult<string>> _) => parent.Value),
            new SelectedForEachAuthoringNode<TestState>(
                typeof(int),
                typeof(ItemState),
                typeof(string),
                (Func<ReadOnlyParentSnapshot<TestState>, IReadOnlyList<int>>)(_ => Array.Empty<int>()),
                WorkflowPartitioner<int>.Items(),
                (Func<ForEachItemInput<int>, ItemState>)(_ => new ItemState(0)),
                [new BranchReturnAuthoringInstruction(
                    typeof(string),
                    (ReadOnlyBranchSnapshot<ItemState> _) => "done")],
                ForEachJoinPolicy.WhenAll,
                ForEachFailurePolicy.FailFast,
                null,
                1,
                (ReadOnlyParentSnapshot<TestState> parent,
                    IReadOnlyList<global::OrcaCore.Core.Building.ForEachItemOutcome<string>> _) => parent.Value)
        };
        authoring.RootNodes.Insert(1, new SelectedIfAuthoringNode<TestState>(_ => true, nested, []));

        var validation = DefinitionCompiler.Compile(authoring);

        validation.IsValid.Should().BeFalse();
        validation.Errors.Where(error => error.Code == DefinitionCompilerCodes.UnsupportedInstruction)
            .Should().HaveCount(3)
            .And.OnlyContain(error =>
                error.Message.Contains("root workflow sequence", StringComparison.Ordinal));
    }

    private static SelectedWorkflowAuthoring<TestState> ManualDefinition(WorkflowExecutionMode mode)
    {
        var authoring = new SelectedWorkflowAuthoring<TestState>(
            DefinitionId.New(),
            DefinitionVersion.Initial,
            mode);
        authoring.RootNodes.Add(new SelectedInitAuthoringNode<TestState>(
            typeof(int[]),
            _ => new TestState([])));
        authoring.RootNodes.Add(new SelectedEndAuthoringNode<TestState>(null, null));
        return authoring;
    }

    private sealed record TestState(IReadOnlyList<int> Items);
    private sealed record BranchState;
    private sealed record ItemState(int Item);
}
