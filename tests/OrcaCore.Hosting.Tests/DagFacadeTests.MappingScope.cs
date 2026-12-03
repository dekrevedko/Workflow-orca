using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Theory]
    [InlineData("ancestor")]
    [InlineData("unrelated")]
    [InlineData("foreign")]
    public async Task OpaqueMapperOutputOutsideDirectDependencies_FailsBeforeAdmission(string source)
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(input => input).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var ancestor = graph.Node(DagNodeId.Create("ancestor"), child.Reference).MapInput(input => input.RunInput);
        var direct = graph.Node(DagNodeId.Create("direct"), child.Reference)
            .DependsOn(ancestor).MapInput(input => input.OutputOf(ancestor) + 1);
        var unrelated = graph.Node(DagNodeId.Create("unrelated"), child.Reference).MapInput(input => input.RunInput + 2);
        var foreignGraph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        foreignGraph.Node(DagNodeId.Create("ancestor"), child.Reference).MapInput(input => input.RunInput);
        var foreign = foreignGraph.Node(DagNodeId.Create("direct"), child.Reference).MapInput(input => input.RunInput);
        var outside = source switch
        {
            "ancestor" => ancestor,
            "unrelated" => unrelated,
            "foreign" => foreign,
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };
        var invalid = graph.Node(DagNodeId.Create("invalid"), child.Reference)
            .DependsOn(direct).MapInput(input => input.OutputOf(outside));
        var blocked = graph.Node(DagNodeId.Create("blocked"), child.Reference)
            .DependsOn(invalid).MapInput(input => input.OutputOf(invalid));
        graph.Node(DagNodeId.Create("transitively-blocked"), child.Reference)
            .DependsOn(blocked).MapInput(input => input.OutputOf(blocked));
        var independent = graph.Node(DagNodeId.Create("independent"), child.Reference).MapInput(input => input.RunInput + 100);

        var plan = graph.Build();
        using var host = CreateHost(1, _ => { }, child);
        await host.StartAsync(token);
        try
        {
            var definition = host.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            var run = (await definition.StartOrGetAsync(7, StartIdempotencyKey.Create("opaque-mapper-scope"), token))
                .GetHandleOrThrow();
            var terminal = await run.WaitForTerminalAsync(token);
            terminal.Status.Should().Be(DagRunStatus.Failed);
            terminal.Nodes.Select(node => node.Status).Should().Equal(
                DagNodeStatus.Succeeded, DagNodeStatus.Succeeded, DagNodeStatus.Succeeded, DagNodeStatus.Failed,
                DagNodeStatus.DependencyBlocked, DagNodeStatus.DependencyBlocked, DagNodeStatus.Succeeded);
            terminal.Nodes[3].Failure!.Code.Should().Be("DAG_INPUT_MAPPING_INVALID");
            terminal.Nodes.Skip(3).Take(3).Should().OnlyContain(node =>
                node.ChildInstanceId == null && node.MappedInputFingerprint == null);
            (await run.GetOutputAsync(independent, token)).Should().Be(new DagNodeOutputResult<int>.Available(107));

            var store = host.Services.GetRequiredService<IWorkflowEventStore>();
            var journal = await store.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(run.RunId.Value), StreamVersion.Empty, token);
            journal.Where(record => record.Kind == DagRunRecordKindV1.InputAdmitted)
                .SelectMany(record => record.ChangedNodes).Select(node => node.Ordinal).Should().Equal(0, 1, 2, 6);
            var rejection = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.MappingFailed).Subject;
            var laterAdmission = journal.Should().ContainSingle(record => record.Kind == DagRunRecordKindV1.InputAdmitted &&
                record.ChangedNodes.Any(node => node.Ordinal == 6)).Subject;
            laterAdmission.StreamVersion.Value.Should().BeGreaterThan(rejection.StreamVersion.Value);
        }
        finally { await StopAsync(host); }
    }
}
