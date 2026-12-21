using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting.ResourceLeases;

namespace OrcaCore.Hosting.Services;

/// <summary>
/// Hosts the durable lane driver's restart-safety loop (DR-033/DR-034): claims internal
/// <c>continue</c> outbox records and advances the referenced instances. On shutdown the loop
/// stops claiming immediately; the in-flight batch finishes its current commits inside a
/// bounded drain window instead of being torn mid-advancement.
/// </summary>
internal sealed class OrcaCoreContinuationPumpHostedService(
    DurableInboxContinuationPump inboxPump,
    DurableContinuationPump pump,
    IOptions<DurableHostedServiceOptions> options,
    TimeProvider timeProvider,
    ILogger<OrcaCoreContinuationPumpHostedService> logger,
    ScopedReservationPromotionPump? promotionPump = null,
    IHostApplicationLifetime? lifetime = null,
    WorkerBacklogDiagnostics? backlog = null,
    DurableContinuationWake? wake = null) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken serviceStop)
    {
        var value = options.Value;
        value.Validate();

        var failureBoundary = new HostedServiceFailureBoundary(
            nameof(OrcaCoreContinuationPumpHostedService),
            logger,
            timeProvider);

        // Start the budget when shutdown begins, even if other hosted
        // services are still stopping. Keep the provider alive for cleanup.
        using var trigger = CancellationTokenSource.CreateLinkedTokenSource(
            serviceStop, lifetime?.ApplicationStopping ?? CancellationToken.None);
        var stop = new CancellationTokenSource();
        Task? stopCallbacks = null;
        var stoppingToken = stop.Token;
        var drainCancellation = new CancellationTokenSource();
        Task drainCallbacks = Task.CompletedTask;
        var drainToken = drainCancellation.Token;
        using var cleanupDeadline = new CancellationTokenSource();
        ITimer? cleanupTimer = null;
        ITimer? drainTimer = null;
        try
        {
            // Arm before waking a suspended loop. Cancellation can otherwise run the
            // loop's finally inline and dispose the registration before it has fired.
            using var stopRegistration = trigger.Token.Register(() =>
            {
                // The 25 s default cancels entered work. Allow conditional writes
                // to settle before disposal, leaving 1 s of the default 30 s host
                // budget. A stalled provider cannot extend this shared deadline.
                cleanupTimer = timeProvider.CreateTimer(_ => cleanupDeadline.Cancel(), null,
                    value.ContinuationDrainTimeout + DurableWorkerPolicy.CleanupAllowance, Timeout.InfiniteTimeSpan);
                drainTimer = timeProvider.CreateTimer(
                    _ => drainCallbacks = drainCancellation.CancelAsync(),
                    null,
                    value.ContinuationDrainTimeout,
                    Timeout.InfiniteTimeSpan);
                stopCallbacks = stop.CancelAsync();
            });

            await pump.RunSchedulerAsync(value.ContinuationPumpBatchSize, value.ExpiredOwnerScanInterval,
                value.ContinuationPumpInterval, value.ContinuationClaimLeaseDuration, wake,
                () => SweepAsync(value, stoppingToken, drainToken),
                action => failureBoundary.RunAsync(_ => action(), value.TransientFailureBackoff, stoppingToken),
                error => logger.LogWarning(error, "Continuation cleanup failed during shutdown."),
                stoppingToken, drainToken, cleanupDeadline.Token).ConfigureAwait(false);
        }
        finally
        {
            stopCallbacks ??= stop.CancelAsync();
            try
            {
                if (drainTimer is not null)
                    await pump.DrainPhysicalAsync(drainCancellation.Token).ConfigureAwait(false);
            }
            finally
            {
                if (drainTimer is not null) await drainTimer.DisposeAsync().ConfigureAwait(false);
                if (cleanupTimer is not null) await cleanupTimer.DisposeAsync().ConfigureAwait(false);
                // CancelAsync publishes cancellation immediately. A user callback
                // can block or throw, so retain its task and defer source disposal
                // until it returns without tying up either timer or the host.
                pump.RetainCleanup(FinishCancellationAsync(stop, stopCallbacks));
                pump.RetainCleanup(FinishCancellationAsync(drainCancellation, drainCallbacks));
            }
        }
    }

    private async Task FinishCancellationAsync(CancellationTokenSource source, Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (Exception error) { logger.LogWarning(error, "Continuation shutdown callback failed."); }
        finally { source.Dispose(); }
    }

    private async Task SweepAsync(
        DurableHostedServiceOptions value,
        CancellationToken admissionToken,
        CancellationToken drainToken)
    {
        if (promotionPump is not null)
            await promotionPump.DrainAsync(value.ContinuationPumpBatchSize, admissionToken, drainToken).ConfigureAwait(false);

        await SweepInboxAsync(token => inboxPump.PumpOnceAsync(value.ContinuationPumpBatchSize, token, admissionToken),
            logger, drainToken, admissionToken).ConfigureAwait(false);

        if (backlog is not null && !admissionToken.IsCancellationRequested)
            await backlog.ObserveAsync(admissionToken).ConfigureAwait(false);
    }

    internal static async Task SweepInboxAsync(Func<CancellationToken, Task> pumpInbox, ILogger logger,
        CancellationToken drainToken, CancellationToken admissionToken)
    {
        if (admissionToken.IsCancellationRequested) return;
        try
        {
            await pumpInbox(drainToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (drainToken.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (admissionToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning(exception,
                "The durable inbox handoff sweep failed. Continuation discovery will still run.");
        }
    }
}
