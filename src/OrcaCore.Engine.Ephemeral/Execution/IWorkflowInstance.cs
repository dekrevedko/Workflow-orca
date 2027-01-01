using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Engine.Ephemeral.Execution;

internal interface IWorkflowInstance
{
    InstanceId InstanceId { get; }

    EphemeralInstanceLifetime Lifetime { get; }

    Exception? OriginalFailure { get; }

    Type StateType { get; }

    object StateObject { get; }

    object CopyState();

    Type? OutputType => null;

    byte[]? CopyOutputPayload() => null;

    bool HasPublishedState { get; }

    void PublishState(EphemeralWorkflowInstanceSnapshot committed);

    EphemeralWorkflowInstanceSnapshot Timeout(DateTimeOffset deadline, DateTimeOffset observedAt);

    EphemeralWorkflowInstanceSnapshot Cancel(DateTimeOffset updatedAt);

    EphemeralWorkflowInstanceSnapshot Terminate(DateTimeOffset updatedAt);

    EphemeralWorkflowInstanceSnapshot MarkStuckIfNoProgress(DateTimeOffset now, TimeSpan threshold);

    CancellationTokenSource CreateLinkedExecutionToken(CancellationToken cancellationToken);

    bool IsCancellationRequested { get; }

    global::OrcaCore.WorkflowCancellationRequestStatus TryRequestCancellation(DateTimeOffset requestedAt);

    void SignalCancellation();

    Task<EphemeralWorkflowInstanceSnapshot?> MatchSubscriptionAsync(DateTimeOffset now,
        CancellationToken cancellationToken) => Task.FromResult<EphemeralWorkflowInstanceSnapshot?>(null);

    EphemeralWorkflowInstanceSnapshot ToSnapshot();

    EphemeralWorkflowInstanceSnapshot GetPublishedSnapshot();
}
