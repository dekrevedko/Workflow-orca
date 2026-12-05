using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using Xunit;

namespace OrcaCore.Hosting.Tests;

public sealed partial class DagFacadeTests
{
    [Fact]
    public async Task VersionAndStructuralFingerprintBindTheStartKeyOwner()
    {
        using var deadline = Deadline();
        var token = deadline.Token;
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var id = DefinitionId.New();
        var v1 = global::OrcaCore.Dag.Dag.Define<int>(id, DefinitionVersion.Initial);
        var v1Node = v1.Node(DagNodeId.Create("value"), child.Reference).MapInput(c => c.RunInput + 1);
        var v1Plan = v1.Build();
        var drifted = global::OrcaCore.Dag.Dag.Define<int>(id, DefinitionVersion.Initial);
        drifted.Node(DagNodeId.Create("value"), child.Reference).MapInput(c => c.RunInput + 2);
        drifted.Build().DefinitionFingerprint.Should().Be(v1Plan.DefinitionFingerprint,
            "opaque mapper code is versioned by the application");
        var v2 = global::OrcaCore.Dag.Dag.Define<int>(id, new DefinitionVersion(2));
        var v2Node = v2.Node(DagNodeId.Create("value"), child.Reference).MapInput(c => c.RunInput + 2);
        var changed = global::OrcaCore.Dag.Dag.Define<int>(id, DefinitionVersion.Initial);
        changed.Node(DagNodeId.Create("changed-structure"), child.Reference).MapInput(c => c.RunInput + 1);
        var changedPlan = changed.Build();
        changedPlan.DefinitionFingerprint.Should().NotBe(v1Plan.DefinitionFingerprint);

        using var host = CreateHost(1, _ => { }, child);
        await host.StartAsync(token);
        try
        {
            var registry = host.Services.GetRequiredService<IDagDefinitionRegistry>();
            var original = registry.Register(v1Plan).GetHandleOrThrow();
            var next = registry.Register(v2.Build()).GetHandleOrThrow();
            var key = StartIdempotencyKey.Create("version-binding-original");
            var run = (await original.StartOrGetAsync(17, key, token)).GetHandleOrThrow();
            (await run.WaitForTerminalAsync(token)).Status.Should().Be(DagRunStatus.Succeeded);
            (await run.GetOutputAsync(v1Node, token)).Should().Be(new DagNodeOutputResult<int>.Available(18));
            var nextRun = (await next.StartOrGetAsync(17, StartIdempotencyKey.Create("version-binding-v2"), token)).GetHandleOrThrow();
            (await nextRun.WaitForTerminalAsync(token)).Status.Should().Be(DagRunStatus.Succeeded);
            (await nextRun.GetOutputAsync(v2Node, token)).Should().Be(new DagNodeOutputResult<int>.Available(19));
            var versionConflict = (await next.StartOrGetAsync(17, key, token)).Should().BeOfType<DagStartResult.Conflict>().Subject.Error;
            versionConflict.ExistingDefinitionVersion.Should().Be(DefinitionVersion.Initial);
            versionConflict.AttemptedDefinitionVersion.Should().Be(new DefinitionVersion(2));
            versionConflict.ExistingDefinitionFingerprint.Should().Be(versionConflict.AttemptedDefinitionFingerprint);
            versionConflict.ExistingInputFingerprint.Should().Be(versionConflict.AttemptedInputFingerprint);

            var storage = host.Services.GetRequiredService<IWorkflowEventStore>();
            using var cold = CreateHost(1, services => services.AddSingleton(storage.GetType(), storage), child);
            var changedHandle = cold.Services.GetRequiredService<IDagDefinitionRegistry>().Register(changedPlan).GetHandleOrThrow();
            var structuralConflict = (await changedHandle.StartOrGetAsync(17, key, token)).Should().BeOfType<DagStartResult.Conflict>().Subject.Error;
            structuralConflict.ExistingDefinitionFingerprint.Should().Be(v1Plan.DefinitionFingerprint);
            structuralConflict.AttemptedDefinitionFingerprint.Should().Be(changedPlan.DefinitionFingerprint);
            structuralConflict.ExistingDefinitionVersion.Should().Be(structuralConflict.AttemptedDefinitionVersion);
            structuralConflict.ExistingInputFingerprint.Should().Be(structuralConflict.AttemptedInputFingerprint);
            var replay = (await original.StartOrGetAsync(17, key, token)).Should().BeOfType<DagStartResult.Accepted>().Subject;
            replay.WasExisting.Should().BeTrue();
            replay.GetHandleOrThrow().RunId.Should().Be(run.RunId);
            (await (await original.GetRunAsync(run.RunId, token)).GetOutputAsync(v1Node, token))
                .Should().Be(new DagNodeOutputResult<int>.Available(18));
        }
        finally { await StopAsync(host); }
    }
}
