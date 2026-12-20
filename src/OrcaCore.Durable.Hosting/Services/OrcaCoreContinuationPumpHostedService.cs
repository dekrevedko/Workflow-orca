using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrcaCore.Abstractions.Providers;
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
    WorkerBacklogDiagnostics? backlog = null) : BackgroundService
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
        using var stop = new CancellationTokenSource();
        var stoppingToken = stop.Token;
        using var drainCancellation = new CancellationTokenSource();
        ITimer? drainTimer = null;
        Task recovery = Task.CompletedTask;
        try
        {
            // Arm before waking a suspended loop. Cancellation can otherwise run the
            // loop's finally inline and dispose the registration before it has fired.
            using var stopRegistration = trigger.Token.Register(() =>
            {
                drainTimer = timeProvider.CreateTimer(
                    _ => drainCancellation.Cancel(),
                    null,
                    value.ContinuationDrainTimeout,
                    Timeout.InfiniteTimeSpan);
                stop.Cancel();
            });

            recovery = pump.RecoverExpiredAsync(value.ContinuationPumpBatchSize, TimeSpan.FromSeconds(5),
                error => logger.LogWarning(error, "Expired workflow activation recovery failed."),
                stoppingToken, drainCancellation.Token);
            await failureBoundary
                .RunAsync(
                    _ => RunOnceAsync(value, stoppingToken, drainCancellation.Token),
                    value.TransientFailureBackoff,
                    stoppingToken)
                .ConfigureAwait(false);
            using var timer = new PeriodicTimer(value.ContinuationPumpInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await failureBoundary
                    .RunAsync(
                        _ => RunOnceAsync(value, stoppingToken, drainCancellation.Token),
                        value.TransientFailureBackoff,
                        stoppingToken)
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await recovery.ConfigureAwait(false);
                if (drainTimer is not null)
                    await pump.DrainPhysicalAsync(drainCancellation.Token).ConfigureAwait(false);
            }
            finally { drainTimer?.Dispose(); }
        }
    }

    private async Task RunOnceAsync(
        DurableHostedServiceOptions value,
        CancellationToken admissionToken,
        CancellationToken drainToken)
    {
        if (promotionPump is not null)
            await promotionPump.DrainAsync(value.ContinuationPumpBatchSize, admissionToken, drainToken).ConfigureAwait(false);

        await RunPumpsOnceAsync(
            token => inboxPump.PumpOnceAsync(value.ContinuationPumpBatchSize, token),
            token =>
            {
                var request = new OutboxClaimRequest(
                    value.ContinuationPumpBatchSize,
                    timeProvider.GetUtcNow(),
                    value.ContinuationClaimLeaseDuration);
                // Request preparation can call application-supplied time code. Admission
                // linearizes after that preparation, directly before the provider claim.
                return admissionToken.IsCancellationRequested ? Task.CompletedTask : pump.PumpOnceAsync(request, token, admissionToken);
            },
            logger,
            drainToken,
            admissionToken).ConfigureAwait(false);

        if (backlog is not null && !admissionToken.IsCancellationRequested)
            await backlog.ObserveAsync(admissionToken).ConfigureAwait(false);
    }

    internal static async Task RunPumpsOnceAsync(
        Func<CancellationToken, Task> pumpInbox,
        Func<CancellationToken, Task> pumpContinuations,
        ILogger logger,
        CancellationToken cancellationToken,
        CancellationToken admissionToken = default)
    {
        if (admissionToken.IsCancellationRequested) return;
        try
        {
            await pumpInbox(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "The durable inbox handoff sweep failed; the shared continuation lane will still run.");
        }

        // A completed inbox commit may create a new Continue after stop. Its durable
        // ownership survives; only a host still admitting work may launch the next pump.
        if (admissionToken.IsCancellationRequested) return;
        await pumpContinuations(cancellationToken).ConfigureAwait(false);
    }
}
