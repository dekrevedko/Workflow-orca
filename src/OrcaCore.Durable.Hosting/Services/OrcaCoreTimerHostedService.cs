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

    internal async Task<int> RunOnceAsync(
        DurableHostedServiceOptions value,
        CancellationToken stoppingToken)
    {
        var due = await DurableTimerDelivery.ClaimAsync(scheduler, value.TimerSweepBatchSize,
            value.TimerClaimLeaseDuration, stoppingToken).ConfigureAwait(false);
        List<Exception>? failures = null;
        var index = 0;
        try
        {
            for (; index < due.Count; index++)
            {
                stoppingToken.ThrowIfCancellationRequested();
                var delivery = due[index];
                var command = delivery.Command;
                try
                {
                    var result = await commandProcessor.ProcessAsync(command, stoppingToken).ConfigureAwait(false);
                    if (ShouldCompleteClaim(result.Outcome))
                    {
                        if (await delivery.CompleteAsync(stoppingToken).ConfigureAwait(false))
                            logger.LogDebug("Completed timer {TimerId} for workflow {InstanceId}.", command.TimerId, command.InstanceId);
                    }
                    else
                    {
                        await delivery.ReleaseAsync(stoppingToken).ConfigureAwait(false);
                    }
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    // One rejected write must not make healthy timers wait for
                    // a second sweep. Report errors to the host after the batch.
                    (failures ??= []).Add(error);
                    await ReleaseOutstandingAsync(index).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            for (; index < due.Count; index++)
                await ReleaseOutstandingAsync(index).ConfigureAwait(false);
        }
        // Preserve the provider exception and stack for a single failed claim.
        if (failures is { Count: 1 }) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures.Single());
        if (failures is not null) throw new AggregateException("Unable to process all due timers.", failures);

        return due.Count;

        async Task ReleaseOutstandingAsync(int outstanding)
        {
            var delivery = due[outstanding];
            try { await delivery.ReleaseAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception error)
            {
                logger.LogWarning(error, "Unable to release timer {TimerId}.", delivery.Command.TimerId);
            }
        }
    }

    private static bool ShouldCompleteClaim(DurableCommandOutcome outcome)
    {
        return outcome is DurableCommandOutcome.Committed or DurableCommandOutcome.NoOp;
    }
}
