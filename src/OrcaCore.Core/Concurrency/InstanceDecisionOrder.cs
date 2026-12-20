namespace OrcaCore.Core.Concurrency;

internal enum InstanceDecision { Final, WorkflowTimeout, Terminate, Cancel, StepTimeout, Result }

/// <summary>CR-030. Evaluate once, under the same serialization as the decision.</summary>
internal static class InstanceDecisionOrder
{
    internal static InstanceDecision Elect(
        bool final, bool workflowExpired, bool terminate, bool cancel, bool stepExpired) =>
        (final, workflowExpired, terminate, cancel, stepExpired) switch
        {
            (true, _, _, _, _) => InstanceDecision.Final,
            (_, true, _, _, _) => InstanceDecision.WorkflowTimeout,
            (_, _, true, _, _) => InstanceDecision.Terminate,
            (_, _, _, true, _) => InstanceDecision.Cancel,
            (_, _, _, _, true) => InstanceDecision.StepTimeout,
            _ => InstanceDecision.Result
        };
}
