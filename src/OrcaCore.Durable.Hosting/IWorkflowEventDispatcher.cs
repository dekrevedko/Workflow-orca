namespace OrcaCore.Durable.Hosting;

/// <summary>Dispatches complete application-shaped outbound workflow events.</summary>
public interface IWorkflowEventDispatcher
{
    ValueTask<WorkflowEventDispatchResult> DispatchAsync(
        WorkflowOutboundEvent outboundEvent,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional contract for a dispatcher bound to one immutable logical transport destination.
/// Register as <see cref="IWorkflowEventDispatcher"/>. Use a stable, non-secret identifier
/// for the actual sink, including any routing configuration that affects delivery. Create
/// a new dispatcher with a distinct identifier when that destination changes.
/// Dispatchers without this proof cannot participate in operator-initiated resends.
/// </summary>
public interface IDestinationBoundWorkflowEventDispatcher : IWorkflowEventDispatcher
{
    /// <summary>Gets the immutable, case-sensitive logical destination of this dispatcher.</summary>
    string Destination { get; }
}
