using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;

namespace OrcaCore.Hosting.ResourceLeases;

// Hints belong to the committing host. The persisted reservation is recovered by the
// operational sweep if the host stops, the queue fills, or the adoption loses a race.
internal sealed class ScopedReservationPromotionQueue
{
    private const int Capacity = 256;
    private readonly Channel<DurableResourceLeaseOwner> hints =
        Channel.CreateBounded<DurableResourceLeaseOwner>(new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true
        });

    internal void Enqueue(DurableResourceLeaseOwner owner) => hints.Writer.TryWrite(owner);
    internal ChannelReader<DurableResourceLeaseOwner> Reader => hints.Reader;
}

internal sealed class ScopedReservationPromotionPump(
    ScopedReservationPromotionQueue pending,
    IWorkflowEventStore events,
    DurableCommandProcessor processor,
    TimeProvider clock,
    ILogger<ScopedReservationPromotionPump> logger)
{
    internal async Task DrainAsync(int limit, CancellationToken admissionToken, CancellationToken cancellationToken)
    {
        for (var i = 0; i < limit && !admissionToken.IsCancellationRequested && pending.Reader.TryRead(out var owner); i++)
        {
            try
            {
                await DurableScopedReservationRecovery.AdoptPromotionAsync(events, processor, owner, clock, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "A resource promotion hint could not be processed. The durable sweep can recover it.");
            }
        }
    }
}
