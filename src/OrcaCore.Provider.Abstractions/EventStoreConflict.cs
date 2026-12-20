using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;

namespace OrcaCore.Abstractions.Providers;

/// <summary>
/// Creates expected event-store conflict results.
/// </summary>
public static class EventStoreConflict
{
    internal static Result<AppendEventsResult> WaitContractMismatch() =>
        Result<AppendEventsResult>.Failure(new WorkflowConcurrencyException(
            "The event contract bound by another registration differs from this wait."));

    /// <summary>
    /// Creates an expected-version mismatch result.
    /// </summary>
    public static Result<AppendEventsResult> ExpectedVersionMismatch(
        StreamVersion expectedVersion,
        StreamVersion actualVersion)
    {
        return Result<AppendEventsResult>.Failure(
            new WorkflowConcurrencyException(
                $"Append expected version '{expectedVersion}' but actual stream version is '{actualVersion}'."));
    }

    /// <summary>
    /// Creates a conflict result for a durable start idempotency key that is already bound.
    /// </summary>
    public static Result<AppendEventsResult> StartIdempotencyKeyAlreadyExists(string idempotencyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);

        return Result<AppendEventsResult>.Failure(
            new WorkflowConcurrencyException(
                $"Start idempotency key '{idempotencyKey}' is already bound to a workflow instance."));
    }

    /// <summary>Creates a conflict result when a globally owned event identity already exists.</summary>
    public static Result<AppendEventsResult> EventIdAlreadyExists(EventId eventId)
    {
        ArgumentNullException.ThrowIfNull(eventId);
        return Result<AppendEventsResult>.Failure(
            new WorkflowConcurrencyException(
                $"Inbound event identity '{eventId}' is already durably owned."));
    }

    /// <summary>Creates a conflict when an inbox route changed after it was inspected.</summary>
    public static Result<AppendEventsResult> InboxRouteChanged(InboxRouteKey route)
    {
        ArgumentNullException.ThrowIfNull(route);
        return Result<AppendEventsResult>.Failure(
            new WorkflowConcurrencyException(
                $"Inbox route '{route.Kind}' changed while a wait/event mutation was being committed."));
    }
}
