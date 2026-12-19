using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Hosting.Services;

/// <summary>
/// Hosts timer processing for applications that opt in.
/// </summary>
internal sealed class OrcaCoreTimerHostedService(
    ITimerScheduler scheduler,
    DurableCommandProcessor commandProcessor,
    IOptions<DurableHostedServiceOptions> options,
    TimeProvider timeProvider,
    ILogger<OrcaCoreTimerHostedService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var value = options.Value;
        value.Validate();

        var failureBoundary = new HostedServiceFailureBoundary(
            nameof(OrcaCoreTimerHostedService),
            logger,
            timeProvider);

        await failureBoundary
            .RunAsync(token => RunOnceAsync(value, token), value.TransientFailureBackoff, stoppingToken)
            .ConfigureAwait(false);
        using var timer = new PeriodicTimer(value.TimerSweepInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await failureBoundary
                .RunAsync(token => RunOnceAsync(value, token), value.TransientFailureBackoff, stoppingToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RunOnceAsync(
        DurableHostedServiceOptions value,
        CancellationToken stoppingToken)
    {
        var now = timeProvider.GetUtcNow();
        var due = await scheduler
            .ClaimDueAsync(
                new TimerClaimRequest(
                    now,
                    value.TimerSweepBatchSize,
                    now,
                    value.TimerClaimLeaseDuration),
                stoppingToken)
            .ConfigureAwait(false);
        var index = 0;
        try
        {
            for (; index < due.Count; index++)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var command = due[index];
                var result = await commandProcessor.ProcessAsync(command, stoppingToken).ConfigureAwait(false);
                if (ShouldCompleteClaim(result.Outcome))
                {
                    await scheduler.CompleteAsync(command.TimerId, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    await scheduler.ReleaseAsync(command.TimerId, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Timer claims have no dispatch attempt. Never release the completed
            // prefix or attempt release after this batch's lease has expired.
            for (; index < due.Count && timeProvider.GetUtcNow() < now + value.TimerClaimLeaseDuration; index++)
            {
                try { await scheduler.ReleaseAsync(due[index].TimerId, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception error)
                {
                    logger.LogWarning(error, "Unable to release timer {TimerId} before shutdown.", due[index].TimerId);
                }
            }
            throw;
        }
    }

    private static bool ShouldCompleteClaim(DurableCommandOutcome outcome)
    {
        return outcome is DurableCommandOutcome.Committed or DurableCommandOutcome.NoOp;
    }
}
