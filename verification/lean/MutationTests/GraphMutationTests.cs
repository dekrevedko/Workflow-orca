using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using Xunit;

public sealed class GraphMutationTests
{
    private static readonly DagRunBindingV1 Binding = new(DefinitionId.New(), DefinitionVersion.Initial, new string('A', 64));

    private static DagRunGraphV1 Graph(params int[][] rows) => new(Binding, "input",
        rows.Select((row, ordinal) => new DagRunNodeV1(ordinal, $"n{ordinal}", Binding, "input", null, row)).ToArray());

    [Fact]
    public void AcceptsEmptyAndUnsortedDiamondWithIndependentRoot()
    {
        Assert.Empty(Graph().Nodes);
        var graph = Graph([3, 1], [2], [], [2], []);
        Assert.Equal(5, graph.Nodes.Count);
        Assert.Equal(new[] { 3, 1 }, graph.Nodes[0].DirectDependencies);
        Assert.Equal(2, Assert.Single(graph.Nodes[3].DirectDependencies));
        Assert.Single(Graph(Array.Empty<int>()).Nodes);
        Assert.Equal(2, Graph([], [0]).Nodes.Count);
    }

    [Fact]
    public void RejectsDuplicateEdges()
    {
        Assert.Contains("duplicate dependency", Assert.Throws<InvalidDataException>(() => Graph([], [0, 0])).Message);
    }

    [Fact]
    public void RejectsInvalidIndicesAndSelfReferences()
    {
        foreach (var dependency in new[] { -1, 0, 2, 3 })
            Assert.Contains("invalid dependency", Assert.Throws<InvalidDataException>(() => Graph([dependency], [])).Message);
    }

    [Fact]
    public void RejectsDisconnectedCycles()
    {
        Assert.Contains("cyclic graph", Assert.Throws<InvalidDataException>(() => Graph([], [3], [1], [2])).Message);
        Assert.Contains("cyclic graph", Assert.Throws<InvalidDataException>(() => Graph([1], [0])).Message);
    }
}
