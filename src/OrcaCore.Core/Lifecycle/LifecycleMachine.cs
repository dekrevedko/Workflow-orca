using System.Collections.Frozen;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Primitives;
using Status = OrcaCore.WorkflowInstanceStatus;

namespace OrcaCore.Core.Lifecycle;

internal static class LifecycleMachine
{
    /// <summary>
    /// The only declaration of the raw workflow transitions. Callers elect the trigger first (CR-030).
    /// Accepting a graceful cancellation is a separate operation, so no rule leads to CancellationRequested.
    /// </summary>
    internal static readonly TransitionTable<Status, LifecycleTrigger, NoFacts, LifecycleReason> Rules = Declare();

    /// <summary>Read-only view of <see cref="Rules"/>.</summary>
    public static readonly FrozenDictionary<LifecycleTransition, Status> Transitions = Rules.Rules
        .Where(rule => rule.Target.HasValue)
        .ToFrozenDictionary(rule => new LifecycleTransition(rule.From, rule.Trigger), rule => rule.Target!.Value);

    public static readonly FrozenSet<Status> TerminalStatuses =
        new[]
        {
            Status.Completed,
            Status.Failed,
            Status.Cancelled,
            Status.Terminated,
            Status.TimedOut
        }.ToFrozenSet();

    public static Result<Status> Fire(Status current, LifecycleTrigger trigger)
    {
        if (Rules.Decide(current, trigger, default).Target is { } target)
        {
            return Result<Status>.Success(target);
        }

        return Result<Status>.Failure(
            new WorkflowLifecycleException(
                $"Lifecycle trigger '{trigger}' is not valid from workflow status '{current}'."));
    }

    private static TransitionTable<Status, LifecycleTrigger, NoFacts, LifecycleReason> Declare()
    {
        var table = TransitionTable<Status, LifecycleTrigger, NoFacts, LifecycleReason>.Create();
        table.Configure(Status.Pending)
            .Permit(LifecycleTrigger.Start, Status.Running, LifecycleReason.Started);
        table.Configure(Status.Running)
            .Permit(LifecycleTrigger.EnterWait, Status.Waiting, LifecycleReason.WaitEntered)
            .Permit(LifecycleTrigger.Park, Status.Waiting, LifecycleReason.Parked)
            .Permit(LifecycleTrigger.Complete, Status.Completed, LifecycleReason.Completed)
            .Permit(LifecycleTrigger.Fail, Status.Failed, LifecycleReason.Failed)
            .Permit(LifecycleTrigger.Cancel, Status.Cancelled, LifecycleReason.Cancelled)
            .Permit(LifecycleTrigger.Terminate, Status.Terminated, LifecycleReason.Terminated)
            .Permit(LifecycleTrigger.Timeout, Status.TimedOut, LifecycleReason.TimedOut);
        table.Configure(Status.Waiting)
            .Permit(LifecycleTrigger.MatchWait, Status.Running, LifecycleReason.WaitMatched)
            .Permit(LifecycleTrigger.Unpark, Status.Running, LifecycleReason.Unparked)
            .Permit(LifecycleTrigger.Cancel, Status.Cancelled, LifecycleReason.Cancelled)
            .Permit(LifecycleTrigger.Terminate, Status.Terminated, LifecycleReason.Terminated)
            .Permit(LifecycleTrigger.Timeout, Status.TimedOut, LifecycleReason.TimedOut);
        table.Configure(Status.CancellationRequested)
            .Permit(LifecycleTrigger.Cancel, Status.Cancelled, LifecycleReason.CleanupSettled)
            .Permit(LifecycleTrigger.Terminate, Status.Terminated, LifecycleReason.Terminated)
            .Permit(LifecycleTrigger.Timeout, Status.TimedOut, LifecycleReason.TimedOut);
        return table.Freeze();
    }
}
