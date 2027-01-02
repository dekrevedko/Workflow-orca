using OrcaCore.Abstractions.Errors;
using OrcaCore.Core.Concurrency;
using OrcaCore.Core.Lifecycle;
using Xunit;

namespace OrcaCore.Core.Tests.Lifecycle;

public sealed class LifecycleRuleMatrixTests
{
    // Reviewed expectations for CR-082. Written by hand. Never derive them from the declared rules.
    private const string Matrix = """
        From                  Start   EnterWait MatchWait Complete  Fail   Cancel    Terminate  Park    Unpark  Timeout
        Pending               Running -         -         -         -      -         -          -       -       -
        Running               -       Waiting   -         Completed Failed Cancelled Terminated Waiting -       TimedOut
        Waiting               -       -         Running   -         -      Cancelled Terminated -       Running TimedOut
        CancellationRequested -       -         -         -         -      Cancelled Terminated -       -       TimedOut
        Completed             -       -         -         -         -      -         -          -       -       -
        Failed                -       -         -         -         -      -         -          -       -       -
        TimedOut              -       -         -         -         -      -         -          -       -       -
        Cancelled             -       -         -         -         -      -         -          -       -       -
        Terminated            -       -         -         -         -      -         -          -       -       -
        """;

    private static readonly int[] Undefined = [int.MinValue, -1, 10, 63, 64, 999, int.MaxValue];

    [Fact]
    public void Matrix_ClassifiesEveryStatusAndTrigger()
    {
        var rows = Cells();
        Assert.Equal(Enum.GetValues<WorkflowInstanceStatus>().Length * Enum.GetValues<LifecycleTrigger>().Length, rows.Count);
        foreach (var status in Enum.GetValues<WorkflowInstanceStatus>())
        foreach (var trigger in Enum.GetValues<LifecycleTrigger>())
            Assert.True(rows.ContainsKey((status, trigger)), $"{status} and {trigger} have no reviewed expectation.");
    }

    [Fact]
    public void Fire_MatchesTheMatrixAndKeepsItsError()
    {
        foreach (var ((status, trigger), expected) in Cells())
        {
            var result = LifecycleMachine.Fire(status, trigger);
            Assert.True(result.IsSuccess == expected.HasValue, $"{status} and {trigger}");
            if (expected is { } target) Assert.Equal(target, result.Value);
            else AssertIllegal(status, trigger);
        }
    }

    [Fact]
    public void Fire_RefusesUndefinedInputsWithTheSameError()
    {
        foreach (var value in Undefined)
        {
            foreach (var trigger in Enum.GetValues<LifecycleTrigger>()) AssertIllegal((WorkflowInstanceStatus)value, trigger);
            foreach (var status in Enum.GetValues<WorkflowInstanceStatus>()) AssertIllegal(status, (LifecycleTrigger)value);
            AssertIllegal((WorkflowInstanceStatus)value, (LifecycleTrigger)value);
        }
    }

    [Fact]
    public void QueryAndDecision_AgreeWithTheMatrix()
    {
        foreach (var ((status, trigger), expected) in Cells())
        {
            var decision = LifecycleMachine.Rules.Decide(status, trigger, default);
            Assert.Equal(expected.HasValue, LifecycleMachine.Rules.CanTransition(status, trigger, default));
            Assert.Equal(expected, decision.Target);
            Assert.Equal(expected.HasValue ? TransitionDisposition.Apply : TransitionDisposition.NoRule, decision.Disposition);
            Assert.Equal(expected.HasValue ? ExpectedReason(status, trigger) : null, decision.Reason);
            Assert.Equal(decision, LifecycleMachine.Rules.Decide(status, trigger, default));
        }

        foreach (var value in Undefined)
        {
            Assert.Equal(new(TransitionDisposition.UnknownInput),
                LifecycleMachine.Rules.Decide((WorkflowInstanceStatus)value, LifecycleTrigger.Cancel, default));
            Assert.Equal(new(TransitionDisposition.UnknownInput),
                LifecycleMachine.Rules.Decide(WorkflowInstanceStatus.Running, (LifecycleTrigger)value, default));
        }
    }

    [Fact]
    public void DeclaredRules_AreExactlyTheMatrix()
    {
        var expected = Cells().Where(cell => cell.Value.HasValue).ToDictionary(cell => cell.Key, cell => cell.Value!.Value);
        Assert.Equal(16, expected.Count);
        Assert.Equal(expected, LifecycleMachine.Rules.Rules.ToDictionary(rule => (rule.From, rule.Trigger), rule => rule.Target!.Value));
        Assert.Equal(expected, LifecycleMachine.Transitions.ToDictionary(pair => (pair.Key.Current, pair.Key.Trigger), pair => pair.Value));
        Assert.All(LifecycleMachine.Rules.Rules, rule => Assert.Null(rule.Guard));
    }

    [Fact]
    public void TerminalOutcomes_AreImmutable()
    {
        foreach (var status in LifecycleMachine.TerminalStatuses)
        foreach (var trigger in Enum.GetValues<LifecycleTrigger>())
            Assert.False(LifecycleMachine.Rules.CanTransition(status, trigger, default), $"{status} and {trigger}");
    }

    [Fact]
    public void CancellationRequest_IsSeparateFromItsSettlement()
    {
        // No raw trigger accepts a cancellation request or withdraws one. Pending cleanup can only settle.
        Assert.DoesNotContain(LifecycleMachine.Rules.Rules, rule => rule.Target == WorkflowInstanceStatus.CancellationRequested);
        var pending = LifecycleMachine.Rules.Rules.Where(rule => rule.From == WorkflowInstanceStatus.CancellationRequested).ToArray();
        Assert.Equal([LifecycleTrigger.Cancel, LifecycleTrigger.Terminate, LifecycleTrigger.Timeout], pending.Select(rule => rule.Trigger));
        Assert.All(pending, rule => Assert.Contains(rule.Target!.Value, LifecycleMachine.TerminalStatuses.AsEnumerable()));
        Assert.Equal(LifecycleReason.CleanupSettled,
            LifecycleMachine.Rules.Decide(WorkflowInstanceStatus.CancellationRequested, LifecycleTrigger.Cancel, default).Reason);
    }

    [Theory]
    [InlineData(WorkflowInstanceStatus.Running)]
    [InlineData(WorkflowInstanceStatus.Waiting)]
    [InlineData(WorkflowInstanceStatus.CancellationRequested)]
    public void ElectedControl_SelectsTheOnlyTransition(WorkflowInstanceStatus status)
    {
        // CR-030. Both deadlines can be due at the same instant as a control, so check all 32 combinations.
        for (var bits = 0; bits < 32; bits++)
        {
            bool final = (bits & 1) != 0, workflowDue = (bits & 2) != 0, terminate = (bits & 4) != 0;
            bool cancel = (bits & 8) != 0, stepDue = (bits & 16) != 0;
            LifecycleTrigger? trigger = InstanceDecisionOrder.Elect(final, workflowDue, terminate, cancel, stepDue) switch
            {
                InstanceDecision.WorkflowTimeout => LifecycleTrigger.Timeout,
                InstanceDecision.Terminate => LifecycleTrigger.Terminate,
                InstanceDecision.Cancel => LifecycleTrigger.Cancel,
                _ => null
            };
            WorkflowInstanceStatus? expected = final ? null
                : workflowDue ? WorkflowInstanceStatus.TimedOut
                : terminate ? WorkflowInstanceStatus.Terminated
                : cancel ? WorkflowInstanceStatus.Cancelled
                : null;
            Assert.Equal(expected, trigger is { } elected ? LifecycleMachine.Rules.Decide(status, elected, default).Target : null);
        }
    }

    private static LifecycleReason ExpectedReason(WorkflowInstanceStatus status, LifecycleTrigger trigger) => trigger switch
    {
        LifecycleTrigger.Start => LifecycleReason.Started,
        LifecycleTrigger.EnterWait => LifecycleReason.WaitEntered,
        LifecycleTrigger.MatchWait => LifecycleReason.WaitMatched,
        LifecycleTrigger.Park => LifecycleReason.Parked,
        LifecycleTrigger.Unpark => LifecycleReason.Unparked,
        LifecycleTrigger.Complete => LifecycleReason.Completed,
        LifecycleTrigger.Fail => LifecycleReason.Failed,
        LifecycleTrigger.Cancel when status == WorkflowInstanceStatus.CancellationRequested => LifecycleReason.CleanupSettled,
        LifecycleTrigger.Cancel => LifecycleReason.Cancelled,
        LifecycleTrigger.Terminate => LifecycleReason.Terminated,
        LifecycleTrigger.Timeout => LifecycleReason.TimedOut,
        _ => throw new ArgumentOutOfRangeException(nameof(trigger))
    };

    private static void AssertIllegal(WorkflowInstanceStatus status, LifecycleTrigger trigger)
    {
        var result = LifecycleMachine.Fire(status, trigger);
        Assert.True(result.IsFailure, $"{status} and {trigger}");
        Assert.Equal($"Lifecycle trigger '{trigger}' is not valid from workflow status '{status}'.",
            Assert.IsType<WorkflowLifecycleException>(result.Error).Message);
    }

    private static Dictionary<(WorkflowInstanceStatus Status, LifecycleTrigger Trigger), WorkflowInstanceStatus?> Cells()
    {
        var lines = Matrix.ReplaceLineEndings("\n").Split('\n')
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        var triggers = lines[0].Skip(1).Select(Enum.Parse<LifecycleTrigger>).ToArray();
        Dictionary<(WorkflowInstanceStatus, LifecycleTrigger), WorkflowInstanceStatus?> cells = [];
        foreach (var line in lines.Skip(1))
        {
            Assert.Equal(triggers.Length + 1, line.Length);
            for (var i = 0; i < triggers.Length; i++)
                cells.Add((Enum.Parse<WorkflowInstanceStatus>(line[0]), triggers[i]),
                    line[i + 1] == "-" ? null : Enum.Parse<WorkflowInstanceStatus>(line[i + 1]));
        }

        return cells;
    }
}
