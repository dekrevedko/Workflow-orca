namespace OrcaCore.Engine.Durable.Driver;

/// <summary>
/// One scheduling opportunity, including reloads and generation changes. A delivery,
/// an expired grant and an inline start use the same limits (DR-083). This object
/// never authorizes entry. Every segment still loads under the current owner.
/// </summary>
internal sealed class DurableDriveVisit(
    DurableDriveMode mode, bool followAdmissions, CancellationToken stop)
{
    private const int MaxFollowUps = 3;
    private const int MaxImmediateDispatches = 2;
    private int followUps;
    private int dispatches;
    private bool retryOffered;

    internal bool IsFollowUp => followUps != 0;
    internal OrcaCoreException? StartRejection { get; private set; }

    internal bool TryContinue(DurableSegmentResult result, bool exhausted = false)
    {
        StartRejection ??= result.StartRejection;
        if (exhausted || stop.IsCancellationRequested || followUps >= MaxFollowUps) return false;

        switch (result.Outcome)
        {
            case DurableSegmentOutcome.PolicyBoundary when result.ImmediateDispatchPending:
                if (!followAdmissions || dispatches >= MaxImmediateDispatches) return false;
                dispatches++;
                break;
            case DurableSegmentOutcome.PolicyBoundary when result.RetryReady:
                if (!followAdmissions || retryOffered) return false;
                retryOffered = true;
                break;
            case DurableSegmentOutcome.PolicyBoundary or DurableSegmentOutcome.ContinuedAsNew:
                if (mode != DurableDriveMode.Opportunistic) return false;
                break;
            case DurableSegmentOutcome.Yielded or DurableSegmentOutcome.Conflict:
                break;
            default:
                // In particular BudgetExhausted wins even with a committed admission.
                return false;
        }

        followUps++;
        return true;
    }
}
