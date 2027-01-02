namespace OrcaCore.Core.Lifecycle;

/// <summary>Why a raw workflow lifecycle transition is permitted.</summary>
internal enum LifecycleReason
{
    Started,
    WaitEntered,
    WaitMatched,
    Parked,
    Unparked,
    Completed,
    Failed,
    Cancelled,
    CleanupSettled,
    Terminated,
    TimedOut
}
