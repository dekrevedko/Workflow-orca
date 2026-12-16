using Microsoft.Extensions.DependencyInjection;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Providers.InMemory;

internal static class Reconciliation
{
    internal sealed record History(int Units, int Pools, int Retries, bool Reverse);

    internal static async Task<string?> CompareAsync(History trace, bool control, Action<bool>? winner = null)
    {
        using var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = services.GetRequiredService<IResourcePoolStore>();
        if (winner != null && (!Microsoft.Coyote.Rewriting.RewritingEngine.IsAssemblyRewritten(store.GetType().Assembly) ||
            !Microsoft.Coyote.Rewriting.RewritingEngine.IsAssemblyRewritten(typeof(DurableResourceLeaseRecovery).Assembly)))
            throw new InvalidOperationException("Missing provider or engine rewrite");
        var owner = InstanceId.Parse("fc30b9a6-f3bc-4965-a324-b9d4564b2361");
        var successor = InstanceId.Parse("4cc6e3d8-d856-4ca7-a802-a85aff0f9fa0");
        var protection = LeaseProtectionToken.Parse("prior");
        var next = LeaseProtectionToken.Parse("next");
        var at = DateTimeOffset.UnixEpoch;
        var requirements = Enumerable.Range(1, trace.Pools)
            .Select(i => new ResourcePoolRequirement($"pool-{i}", trace.Units + i)).ToArray();
        foreach (var pool in requirements)
            await store.UpsertPoolAsync(new(pool.PoolName, pool.Count, TimeSpan.FromMinutes(1)), default);
        var initial = await store.AcquireAsync(new(owner, "held", requirements, at, null)
            { ProtectionToken = protection, FiberId = new FiberId("root") }, default);
        var queued = await store.AcquireAsync(new(successor, "waiting", requirements, at, null)
            { ProtectionToken = next, FiberId = new FiberId("root") }, default);
        if (initial.Status != ResourcePoolAcquireStatus.Granted || initial.Tickets.Count != trace.Pools ||
            queued.Status != ResourcePoolAcquireStatus.Queued) return "invalid grant setup";

        var a = StopConfirmationId.Create("a");
        var b = StopConfirmationId.Create("b");
        Task<ResourcePoolStopConfirmationStatus> Release(StopConfirmationId id) =>
            store.ConfirmAndReleaseAsync(new(owner, "held", protection, id, at), default);
        var left = Task.Run(() => Release(a));
        var right = Task.Run(() => Release(b));
        var first = await left;
        var second = await right;
        var won = first == ResourcePoolStopConfirmationStatus.Released;
        if ((won ? second : first) != ResourcePoolStopConfirmationStatus.AlreadyConfirmed ||
            (won ? first : second) != ResourcePoolStopConfirmationStatus.Released) return "confirmation winners";
        winner?.Invoke(won);
        var id = won ? a : b;
        for (int i = 0; i < trace.Retries; i++)
            if (await Release(i % 2 == 0 ? a : b) != ResourcePoolStopConfirmationStatus.AlreadyConfirmed)
                return "non-idempotent confirmation";
        if (await store.ConfirmAndReleaseAsync(new(successor, "waiting", next, id, at), default)
                != ResourcePoolStopConfirmationStatus.ConfirmationConflict)
            return "confirmation reused for foreign token";
        var receipt = (await store.GetReleaseEvidenceAsync(protection, default)).Value;
        if (receipt.ConfirmationId?.Value != id.Value ||
            !(await store.GetConfirmationBindingAsync(id, default)).Value.Equals(protection))
            return "wrong retained winner";
        foreach (var p in requirements)
        {
            var pool = (await store.GetPoolAsync(p.PoolName, default)).Value;
            if (pool.Capacity != p.Count || pool.AvailableCapacity != 0 || pool.HeldTickets.Count != 1 ||
                !pool.HeldTickets[0].HolderInstanceId.Equals(successor) || pool.HeldTickets[0].Count != p.Count ||
                pool.QueuedWaiters.Count != 0 || pool.HeldTickets[0].ProviderGeneration <=
                    initial.Tickets.Single(t => t.PoolName == p.PoolName).ProviderGeneration)
                return "capacity lost or granted twice";
        }

        var lease = new DurableOwnedObligationState
        {
            Kind = DurableOwnedObligationKind.Resource, ObligationId = "grant", FiberId = "root",
            RegistrationSequence = 1, HolderKey = "held", ProtectionToken = protection.Value,
            LeasePhase = nameof(DurableLeaseObligationPhase.Quarantined), LeaseRequirements = requirements
        };
        bool Close(ResourcePoolReleaseEvidence evidence) =>
            DurableResourceLeaseRecovery.CanCloseQuarantinedLease(owner, lease, initial.Tickets, evidence);
        var group = receipt.ReleasedTickets.ToArray();
        if (trace.Reverse) Array.Reverse(group);
        if (!Close(receipt with { ReleasedTickets = group })) return "complete release rejected";
        if (Close(receipt with { HolderInstanceId = successor }) || Close(receipt with { HolderKey = "waiting" }) ||
            Close(receipt with { ProtectionToken = next }) ||
            Close(receipt with { ReleasedTickets = group[1..] }) ||
            Close(receipt with { ReleasedTickets = [.. group, group[0]] }))
            return "unauthorized quarantine closure";
        var t = group[0];
        foreach (var wrong in new[]
        {
            t with { ProviderGeneration = t.ProviderGeneration + 1 }, t with { TicketId = Guid.Empty },
            t with { Count = t.Count + 1 }, t with { PoolName = "other" }, t with { HolderInstanceId = successor },
            t with { HolderKey = "waiting" }, t with { FiberId = new FiberId("other") },
            t with { AcquiredAt = at.AddTicks(1) }, t with { ExpiresAt = at.AddTicks(2) },
            t with { ReviewDeadline = at.AddTicks(3) }
        })
        {
            var damaged = receipt with { ReleasedTickets = [wrong, .. group[1..]] };
            bool accepted = control
                ? damaged.ReleasedTickets.All(row => initial.Tickets.Any(original => original.TicketId == row.TicketId))
                : Close(damaged);
            if (accepted)
                return "accepted mismatched ticket";
        }
        return null;
    }
}
