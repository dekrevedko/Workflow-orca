using System.Diagnostics.Metrics;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Core.Compilation;

namespace OrcaCore.Engine.Ephemeral.Execution;

// Membership, receipt publication and the lifetime pin use the host visibility gate.
// The lane alone may select a delivery for a live occurrence or commit its consumption.
internal sealed class EphemeralSubscriptionRouting : IDisposable
{
    private const int MaxTargets = 1024;
    private const int MaxPending = 1024;
    private const int ReceiptLimit = 4096;
    private readonly EphemeralWorkflowEngine engine;
    private readonly TimeProvider clock;
    internal Meter Meter { get; } = new(OrcaCoreDiagnostics.EphemeralSourceName);
    private object Gate => engine.VisibilityGate;
    private readonly Dictionary<(WorkflowEventContract, CorrelationId?), HashSet<Member>> members = [];
    private readonly Dictionary<InstanceId, List<Member>> byInstance = [];
    private readonly Dictionary<(DefinitionId, WorkflowEventContract, CorrelationId), (IWorkflowInstance Instance, RuntimeWaitRecord Wait)> exclusive = [];
    private readonly HashSet<(InstanceId, EventName)> parked = [];
    private readonly HashSet<WaitId> reserved = [];
    private readonly Dictionary<WaitId, Delivery> replies = [];
    private readonly Dictionary<EventId, Receipt> receipts = [];
    private readonly Dictionary<InstanceId, List<Delivery>> pending = [];
    private readonly Queue<EventId> completed = [];
    private readonly Dictionary<InstanceId, Dictionary<EventId, string>> exact = [];
    private readonly Dictionary<EventId, int> exactCount = [];
    private long undeliverable;
    private long consumedCount;
    private long capacityFailures;

    internal EphemeralSubscriptionRouting(EphemeralWorkflowEngine engine, TimeProvider clock)
    {
        this.engine = engine;
        this.clock = clock;
        // Listeners can retain published instruments beyond Meter.Dispose().
        // Observing a subscription must not extend the engine or DI lifetime.
        var source = new WeakReference<EphemeralSubscriptionRouting>(this);
        Meter.CreateObservableGauge("orca.subscription.pending",
            () => source.TryGetTarget(out var target) ? target.Backlog.Pending : 0L, "{deliveries}");
        Meter.CreateObservableGauge("orca.subscription.oldest_age",
            () => source.TryGetTarget(out var target) ? target.Backlog.Oldest.TotalSeconds : 0d, "s");
        Meter.CreateObservableCounter("orca.subscription.undeliverable",
            () => source.TryGetTarget(out var target) ? target.Statistics.Undeliverable : 0L);
        Meter.CreateObservableCounter("orca.subscription.consumed",
            () => source.TryGetTarget(out var target) ? Interlocked.Read(ref target.consumedCount) : 0L);
        Meter.CreateObservableCounter("orca.subscription.capacity_failures",
            () => source.TryGetTarget(out var target) ? Interlocked.Read(ref target.capacityFailures) : 0L);
    }

    public void Dispose() => Meter.Dispose();

    internal (long Pending, TimeSpan Oldest) Backlog
    {
        get
        {
            var oldest = DateTimeOffset.MaxValue;
            long count = 0;
            lock (Gate)
                foreach (var receipt in receipts.Values)
                {
                    if (receipt.Remaining == 0) continue;
                    count += receipt.Remaining;
                    if (oldest > receipt.AcceptedAt) oldest = receipt.AcceptedAt;
                }
            if (count == 0) return (0, TimeSpan.Zero);
            var now = clock.GetUtcNow();
            return (count, now > oldest ? now - oldest : TimeSpan.Zero);
        }
    }

    private InvalidOperationException Full(string message)
    {
        Interlocked.Increment(ref capacityFailures);
        return new InvalidOperationException(message);
    }

    private sealed record Member(IWorkflowInstance Instance, DefinitionId Definition, CompiledSubscription Subscription,
        CorrelationId? Filter, WorkflowEventContract Contract, string Digest);

    internal sealed class Receipt(WorkflowInboundEvent source, string fingerprint, InstanceId[] targets, DateTimeOffset acceptedAt)
    {
        internal readonly EventId Id = source.EventId;
        internal readonly DateTimeOffset AcceptedAt = acceptedAt;
        internal readonly string Fingerprint = fingerprint;
        internal readonly InstanceId[] Targets = targets;
        internal int Remaining = targets.Length;
    }

    internal sealed record Delivery(Receipt Receipt, IWorkflowInstance Target, EventEnvelope Envelope,
        EventName? Subscription, WaitId? Reply, EphemeralInstanceLifetime.WorkLease Pin);

    internal (int Unresolved, int Settled, long Undeliverable) Statistics
    {
        get { lock (Gate) return (receipts.Count - completed.Count, completed.Count, undeliverable); }
    }

    internal void Activate(IWorkflowInstance instance, DefinitionId definition,
        IReadOnlyList<CompiledSubscription> subscriptions, IReadOnlyDictionary<EventName, CorrelationId?> filters)
    {
        if (subscriptions.Count == 0) return;
        var entries = subscriptions.SelectMany(subscription => subscription.Contracts.Select(contract =>
            new Member(instance, definition, subscription, filters[subscription.Name], contract, subscription.BindingDigest))).ToList();
        lock (Gate)
        {
            if (instance.Lifetime.IsTerminal) return;
            byInstance.Add(instance.InstanceId, entries);
            foreach (var member in entries)
            {
                var key = (member.Contract, member.Filter);
                if (!members.TryGetValue(key, out var set)) members[key] = set = [];
                set.Add(member);
            }
        }
    }

    internal Action Park(IWorkflowInstance instance, DefinitionId definition, RuntimeWaitRecord wait, Action? release)
    {
        var id = instance.InstanceId;
        var key = (definition, wait.EventContract, wait.CorrelationId!);
        lock (Gate)
        {
            if (wait.Subscription is { } subscription) parked.Add((id, subscription.Name));
            else exclusive[key] = (instance, wait);
        }
        return () =>
        {
            Delivery? rejected = null;
            lock (Gate)
            {
                if (wait.Subscription is { } subscription) parked.Remove((id, subscription.Name));
                else if (exclusive.TryGetValue(key, out var entry) && entry.Wait == wait) exclusive.Remove(key);
                replies.TryGetValue(wait.WaitId, out rejected);
            }
            release?.Invoke();
            if (rejected is not null) Resolve(rejected, consumed: false);
        };
    }

    // An exact delivery reserves its ID before leaving the owner for authored work.
    // Receipts for shared deliveries live in one place only, so evicting one also
    // removes its entire set of per-target identities.
    internal EphemeralEventRouteStatus? ClassifyExact(InstanceId id, EventId evt, string fingerprint)
    {
        lock (Gate)
        {
            if (receipts.ContainsKey(evt)) return EphemeralEventRouteStatus.EventConflict;
            return exact.TryGetValue(id, out var table) && table.TryGetValue(evt, out var prior)
                ? prior == fingerprint ? EphemeralEventRouteStatus.Duplicate : EphemeralEventRouteStatus.EventConflict
                : null;
        }
    }

    internal EphemeralEventRouteStatus? BeginExact(InstanceId id, EventId evt, string fingerprint, WaitId wait)
    {
        lock (Gate)
        {
            if (ClassifyExact(id, evt, fingerprint) is { } prior) return prior;
            if (!reserved.Add(wait)) return EphemeralEventRouteStatus.NoActiveWait;
            if (!exact.TryGetValue(id, out var table)) exact[id] = table = [];
            table.Add(evt, fingerprint);
            exactCount[evt] = exactCount.GetValueOrDefault(evt) + 1;
            return null;
        }
    }

    internal void EndExact(InstanceId id, EventId evt, WaitId wait, bool committed)
    {
        lock (Gate)
        {
            reserved.Remove(wait);
            if (!committed && exact.TryGetValue(id, out var table) && table.Remove(evt)) ReleaseExact(evt);
        }
    }

    internal void ForgetExact(InstanceId id)
    {
        lock (Gate)
            if (exact.Remove(id, out var table))
                foreach (var evt in table.Keys) ReleaseExact(evt);
    }

    private void ReleaseExact(EventId evt)
    {
        if (--exactCount[evt] == 0) exactCount.Remove(evt);
    }

    internal int Count(InstanceId id)
    {
        lock (Gate) return (exact.GetValueOrDefault(id)?.Count ?? 0) +
            receipts.Values.Count(receipt => receipt.Targets.Contains(id));
    }

    internal async ValueTask<EphemeralEventRouteResult> RouteAsync(WorkflowInboundEvent source,
        WorkflowEventRoute.Subscriptions route, string fingerprint, CancellationToken token)
    {
        var contract = source.EventContract;
        var type = contract.BoundPayloadType;
        var schema = WorkflowWireSchema.Digest(type);
        var nominal = WorkflowWireSchema.Nominal(type);
        var acceptedAt = clock.GetUtcNow();
        var targets = new List<(IWorkflowInstance Instance, Member? Member, WaitId? Reply)>();
        var wake = new List<Delivery>();
        var pins = new List<EphemeralInstanceLifetime.WorkLease>();
        InstanceId? reply = null;
        try
        {
            lock (Gate)
            {
                token.ThrowIfCancellationRequested();
                engine.HostLifetime.RequireRunning();
                if (receipts.TryGetValue(source.EventId, out var prior))
                    return new(prior.Fingerprint == fingerprint ? EphemeralEventRouteStatus.Duplicate
                        : EphemeralEventRouteStatus.EventConflict, null);
                if (exactCount.ContainsKey(source.EventId)) return new(EphemeralEventRouteStatus.EventConflict, null);
                if (route.ReplyDefinitionId is { } definition)
                {
                    if (!exclusive.TryGetValue((definition, contract, source.CorrelationId), out var owner) ||
                        !owner.Instance.Lifetime.IsAccepted || owner.Instance.Lifetime.IsTerminal ||
                        owner.Wait.Status != "Active" || reserved.Contains(owner.Wait.WaitId))
                        return new(EphemeralEventRouteStatus.NoActiveWait, null);
                    reply = owner.Instance.InstanceId;
                    targets.Add((owner.Instance, null, owner.Wait.WaitId));
                }

                if (!engine.Contracts.TryGetReader(contract.EventName.Value, contract.Version.Value, out var reader) ||
                    reader != type)
                    throw new NotSupportedException("The incoming event does not match a registered reader.");
                foreach (var filter in new CorrelationId?[] { null, source.CorrelationId })
                {
                    if (!members.TryGetValue((contract, filter), out var set)) continue;
                    foreach (var member in set)
                    {
                        if (member.Definition.Equals(route.ReplyDefinitionId) || member.Instance.Lifetime.IsTerminal) continue;
                        if (targets.Count >= MaxTargets)
                        {
                            Interlocked.Increment(ref capacityFailures);
                            return new(EphemeralEventRouteStatus.FanoutLimitExceeded, null);
                        }
                        targets.Add((member.Instance, member, null));
                    }
                }
                if (receipts.Count - completed.Count >= ReceiptLimit)
                    throw Full("The host has reached its unresolved subscription receipt limit.");
                foreach (var target in targets)
                {
                    if (AuthoredInvocation.Contains(target.Instance.Lifetime))
                        throw new WorkflowRoutingException("A workflow callback cannot route an event to its own active instance.");
                    if (pending.TryGetValue(target.Instance.InstanceId, out var queue) && queue.Count >= MaxPending)
                        throw Full("A subscription target has reached its pending delivery limit.");
                }

                var receipt = new Receipt(source, fingerprint, targets.Select(t => t.Instance.InstanceId).ToArray(), acceptedAt);
                var envelopes = new Dictionary<string, EventEnvelope>(StringComparer.Ordinal);
                var batch = new List<Delivery>(targets.Count);
                foreach (var (instance, member, occurrence) in targets)
                {
                    if (!instance.Lifetime.TryPin(out var pin)) throw new InvalidOperationException("A target retired during admission.");
                    pins.Add(pin!);
                    // Payload bytes are immutable and each projection is detached. A fanout
                    // needs only one envelope per distinct approved family proof.
                    var digest = member?.Digest ?? string.Empty;
                    if (!envelopes.TryGetValue(digest, out var envelope))
                    {
                        envelope = new EventEnvelope(source.EventId, member?.Contract ?? contract,
                            source.CorrelationId, source.OccurredAt, source.PayloadBytes, source.CausationEventId,
                            nominal, false, schema, member?.Digest);
                        envelopes.Add(digest, envelope);
                    }
                    batch.Add(new(receipt, instance, envelope, member?.Subscription.Name, occurrence, pin!));
                }
                token.ThrowIfCancellationRequested();
                receipts.Add(receipt.Id, receipt);
                foreach (var delivery in batch)
                {
                    var id = delivery.Target.InstanceId;
                    if (!pending.TryGetValue(id, out var queue)) pending[id] = queue = [];
                    queue.Add(delivery);
                    if (delivery.Reply is { } waiter)
                    {
                        reserved.Add(waiter);
                        replies.Add(waiter, delivery);
                    }
                    if (delivery.Subscription is null || parked.Contains((id, delivery.Subscription))) wake.Add(delivery);
                }
                pins.Clear(); // ownership transferred atomically to the pending references
                if (batch.Count == 0) Settle(receipt);
            }
        }
        finally
        {
            foreach (var pin in pins) pin.Dispose();
        }

        // Every wake has its own lane. A caller leaving after publication cannot cancel it.
        await Task.WhenAll(wake.Select(engine.WakeSubscriptionAsync)).WaitAsync(token).ConfigureAwait(false);
        return new(EphemeralEventRouteStatus.Accepted, reply);
    }

    internal Delivery? Oldest(InstanceId id, RuntimeWaitRecord wait)
    {
        lock (Gate)
            return pending.GetValueOrDefault(id)?.FirstOrDefault(delivery => wait.Subscription is { } subscription
                ? subscription.Name.Equals(delivery.Subscription)
                : wait.WaitId.Equals(delivery.Reply));
    }

    internal void Resolve(Delivery delivery, bool consumed)
    {
        lock (Gate)
        {
            var id = delivery.Target.InstanceId;
            if (!pending.TryGetValue(id, out var queue) || !queue.Remove(delivery)) return;
            if (queue.Count == 0) pending.Remove(id);
            if (delivery.Reply is { } waiter)
            {
                reserved.Remove(waiter);
                replies.Remove(waiter);
            }
            if (consumed) Interlocked.Increment(ref consumedCount);
            else undeliverable++;
            if (--delivery.Receipt.Remaining == 0) Settle(delivery.Receipt);
        }
        delivery.Pin.Dispose();
    }

    private void Settle(Receipt receipt)
    {
        completed.Enqueue(receipt.Id);
        if (completed.Count > ReceiptLimit) receipts.Remove(completed.Dequeue());
    }

    internal void Retire(InstanceId id)
    {
        Delivery[] residual;
        lock (Gate)
        {
            if (byInstance.Remove(id, out var entries))
                foreach (var member in entries)
                {
                    var key = (member.Contract, member.Filter);
                    var set = members[key];
                    set.Remove(member);
                    if (set.Count == 0) members.Remove(key);
                }
            residual = pending.GetValueOrDefault(id)?.ToArray() ?? [];
        }
        foreach (var delivery in residual) Resolve(delivery, consumed: false);
    }
}
