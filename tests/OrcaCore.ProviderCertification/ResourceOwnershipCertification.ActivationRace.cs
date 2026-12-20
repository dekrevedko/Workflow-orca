using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceOwnershipCertification
{
    private static async Task ActivationCasLoserAsync(Fixture f)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(f.Ct);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loserGate = new Capture(null, f);
        var observer = new StopAtConflict(stop);
        var probe = new ActivationAppendProbe(f.Events, reached, resume);
        await using var loser = f.Actor();
        var drive = f.Runtime(loser, loserGate, probe, observer).DriveAsync(f.Instance, stop.Token);
        try
        {
            if (await Task.WhenAny(reached.Task, drive).WaitAsync(f.Ct) == drive)
            { await drive; throw new InvalidOperationException("Activation candidate did not reach its real W append."); }
            Assert.Equal(f.Checkpoint.StreamVersion, probe.Proposal!.ExpectedVersion);
            var winnerGate = new Capture(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed, f);
            await using var winner = f.Actor();
            var contender = f.Runtime(winner, winnerGate);
            Assert.Equal(DurableSegmentOutcome.BudgetExhausted, (await contender.DriveAsync(f.Instance, f.Ct)).Outcome);
            Assert.Empty(winnerGate.Facts);
            await InstanceOwnerTests.ExpireOwnerAsync(f.Events, f.Instance, f.Ct);
            await Assert.ThrowsAsync<Cut>(() => contender.DriveAsync(f.Instance, f.Ct));
            var winningW = (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value;
            var winningG = await f.Governance.LoadLatestAsync(f.Partition, f.Ct);
            Assert.Equal(2, winnerGate.Facts.Count);
            Assert.Equal(DurableResourceLeaseCommitBarrier.WorkflowActivationCommitted, winnerGate.Facts[0].Barrier);
            Assert.Equal(winningW.StreamVersion.Value, winnerGate.Facts[0].WorkflowVersion);
            resume.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drive);
            Assert.True(observer.SawConflict, "R03.RealActivationConflict: the losing activation must lose its actual W append");
            Assert.True(probe.Rejected, "R03.RealActivationConflict: native storage must reject the stale activation batch");
            Assert.True(loserGate.Facts.Count == 0, "R03.NoLoserActivationFact: a losing W activation must emit neither B3 nor B4");
            Assert.Equal(winningW.StreamVersion, (await f.Events.LoadCheckpointAsync(f.Instance, f.Ct)).Value.StreamVersion);
            AssertHead(winningG, await f.Governance.LoadLatestAsync(f.Partition, f.Ct), "R03.LosingActivationReadOnly");
            Assert.Equal(0, f.Body.Calls);
        }
        finally
        {
            stop.Cancel(); resume.TrySetResult();
            try { await drive; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
    private sealed class ActivationAppendProbe : DagEventStoreProbe
    {
        private readonly TaskCompletionSource reached;
        private readonly TaskCompletionSource resume;
        internal ProviderCommitBatch? Proposal;
        internal bool Rejected;
        internal ActivationAppendProbe(IWorkflowEventStore inner, TaskCompletionSource reached, TaskCompletionSource resume)
        { Inner = inner; this.reached = reached; this.resume = resume; }
        public override async Task<OrcaCore.Abstractions.Primitives.Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            if (batch.Checkpoint?.LastStepPath != "owned-suspension-recovery") return await base.AppendAsync(batch, token);
            Proposal = batch; reached.TrySetResult(); await resume.Task.WaitAsync(token);
            var result = await base.AppendAsync(batch, token); Rejected = result.IsFailure; return result;
        }
    }
    private sealed class StopAtConflict(CancellationTokenSource stop) : IDurableDriverObserver
    {
        internal bool SawConflict;
        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation, CancellationToken cancellationToken)
        {
            if (observation.Outcome == nameof(DurableSegmentOutcome.Conflict)) { SawConflict = true; stop.Cancel(); }
            return ValueTask.CompletedTask;
        }
        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
