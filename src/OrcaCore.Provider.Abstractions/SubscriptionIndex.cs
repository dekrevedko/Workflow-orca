using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Abstractions.Providers;

// One workflow transaction owns the index under the InMemory gate or SQL Server locks.
// Index keys distinguish wildcard correlation from a specific correlation without
// assigning any special meaning to an application string.
internal sealed record SubscriptionRegistration(InstanceId Instance, DefinitionId Definition,
    DurableSubscription[] Interests);

internal sealed class SubscriptionIndex
{
    private readonly Dictionary<InstanceId, SubscriptionRegistration> current = [];
    private readonly Dictionary<(string Name, int Version, string? Key),
        Dictionary<InstanceId, DurableSubscription>> members = [];

    internal SubscriptionRegistration[] Capture() => current.Values.ToArray();

    internal void Add(SubscriptionRegistration record)
    {
        if (record.Interests.Length == 0 || !current.TryAdd(record.Instance, record)) return;
        foreach (var interest in record.Interests)
        foreach (var member in interest.Members)
        {
            var key = (member.EventName, member.Version, interest.Correlation);
            if (!members.TryGetValue(key, out var list)) members[key] = list = [];
            list.Add(record.Instance, interest);
        }
    }

    internal void Remove(InstanceId instance)
    {
        if (!current.Remove(instance, out var record)) return;
        foreach (var interest in record.Interests)
        foreach (var member in interest.Members)
        {
            var key = (member.EventName, member.Version, interest.Correlation);
            var list = members[key];
            list.Remove(instance);
            if (list.Count == 0) members.Remove(key);
        }
    }

    internal DurableSubscription? Find(InstanceId id, DurableEventEnvelope envelope) =>
        current.TryGetValue(id, out var owner) ? owner.Interests.SingleOrDefault(x => x.Matches(envelope)) : null;

    internal IEnumerable<(InstanceId Instance, DefinitionId Definition, DurableSubscription? Interest)> Audience(
        DurableEventEnvelope envelope)
    {
        foreach (var filter in new[] { null, envelope.CorrelationId.Value })
        {
            if (!members.TryGetValue((envelope.EventName, envelope.EventContractVersion, filter), out var list)) continue;
            foreach (var (instance, interest) in list)
            {
                var owner = current[instance];
                if (!owner.Definition.Equals(envelope.Route.DefinitionId) && interest.Matches(envelope))
                    yield return (instance, owner.Definition, interest);
            }
        }
    }

    internal InboxAcceptanceCommitResult Accept(InboxAcceptance acceptance, int maximum,
        Dictionary<EventId, InboxRecord> roots,
        Dictionary<(EventId EventId, InstanceId InstanceId), InboxRecord> copies,
        Dictionary<InboxRouteKey, long> revisions, ref long sequence,
        IEnumerable<WorkflowProjectionSnapshot>? fanout, Func<InstanceId, bool>? initialized = null)
    {
        var input = acceptance.Envelope;
        if (roots.TryGetValue(input.EventId, out var prior))
        {
            var result = prior.EnvelopeFingerprint == acceptance.EnvelopeFingerprint
                ? InboxAcceptanceCommitDisposition.Duplicate : InboxAcceptanceCommitDisposition.Conflict;
            return new(result, Detach(prior)) { DefinitionFanoutTargets = copies.Keys
                .Where(k => k.EventId.Equals(input.EventId)).Select(k => k.InstanceId).OrderBy(id => id.Value).ToArray() };
        }

        var reply = fanout is null && input.Route.DefinitionId is { } definition
            ? InboxRouteKey.Correlation(definition, EventName.Create(input.EventName),
                new EventContractVersion(input.EventContractVersion), input.CorrelationId) : null;
        var candidates = fanout is null ? Audience(input) : fanout.Select(s =>
            (Instance: s.InstanceId, Definition: s.DefinitionId, Interest: Find(s.InstanceId, input)));
        var recipients = candidates.Take(checked(Math.Min(maximum, 1024) + 1)).OrderBy(x => x.Instance.Value).ToArray();
        if (recipients.Length + (reply is null ? 0 : 1) > Math.Min(maximum, 1024))
            return new(InboxAcceptanceCommitDisposition.FanoutLimitExceeded, null);

        var ids = recipients.Where(r => r.Interest is not null || initialized?.Invoke(r.Instance) != true)
            .Select(r => r.Instance).ToHashSet();
        foreach (var group in copies.Values.Where(row => row.State == InboxRecordState.Received &&
                     row.InstanceId is not null && ids.Contains(row.InstanceId) &&
                     (row.BindingDigest is not null || !(initialized?.Invoke(row.InstanceId) ?? current.ContainsKey(row.InstanceId))))
                     .GroupBy(row => row.InstanceId))
            if (group.Count() >= 1024)
                throw new InvalidOperationException("Subscriber capacity exhausted. Retry the original event later.");

        var root = Detach(new InboxRecord(null, input.EventId, acceptance.EnvelopeFingerprint, InboxRecordState.Received)
        {
            Envelope = input, Route = reply, AcceptedAt = acceptance.AcceptedAt,
            AcceptanceSequence = reply is null ? 0 : ++sequence
        });
        roots.Add(input.EventId, root);
        if (reply is not null) revisions[reply] = revisions.GetValueOrDefault(reply) + 1;
        foreach (var (target, targetDefinition, interest) in recipients)
        {
            var route = interest is null
                ? InboxRouteKey.DefinitionFanoutTarget(target, targetDefinition, EventName.Create(input.EventName),
                    new EventContractVersion(input.EventContractVersion), input.CorrelationId)
                : InboxRouteKey.SubscriptionTarget(target, targetDefinition, interest.Name);
            copies.Add((input.EventId, target), root with
            {
                InstanceId = target, Route = route, BindingDigest = interest?.BindingDigest, AcceptanceSequence = ++sequence
            });
            revisions[route] = revisions.GetValueOrDefault(route) + 1;
        }
        return new(InboxAcceptanceCommitDisposition.Accepted, Detach(root))
        {
            DefinitionFanoutTargets = recipients.Select(x => x.Instance).ToArray()
        };
    }

    internal void Apply(ProviderCommitBatch batch, Dictionary<(EventId EventId, InstanceId InstanceId), InboxRecord> copies,
        Dictionary<InboxRouteKey, long> revisions, DateTimeOffset now)
    {
        var id = batch.StreamId.InstanceId;
        var terminal = batch.InboxTargetPoisonOperations.Count != 0;
        if (terminal) Remove(id);
        else if (batch.Subscriptions is { Length: > 0 } interests)
            Add(new(id, batch.Checkpoint!.DefinitionId!, interests));
        else return;

        foreach (var (key, row) in copies.Where(pair => pair.Key.InstanceId.Equals(id) &&
                     pair.Value.State == InboxRecordState.Received).ToArray())
        {
            if (terminal)
            {
                copies[key] = row with
                {
                    State = InboxRecordState.Poisoned, PoisonCode = DurableInboxPoisonCodes.FanoutTargetTerminal,
                    FirstFailureAt = row.FirstFailureAt ?? now, LastFailureAt = now, Revision = row.Revision + 1
                };
            }
            else if (row.Route?.Kind == InboxRouteKinds.DefinitionFanoutTarget &&
                Find(id, row.Envelope!) is { } interest)
            {
                var route = InboxRouteKey.SubscriptionTarget(id, batch.Checkpoint!.DefinitionId!, interest.Name);
                copies[key] = row with { Route = route, BindingDigest = interest.BindingDigest, Revision = row.Revision + 1 };
                revisions[route] = revisions.GetValueOrDefault(route) + 1;
            }
            else continue;
            if (row.Route is { } previous) revisions[previous] = revisions.GetValueOrDefault(previous) + 1;
        }
    }

    private static InboxRecord Detach(InboxRecord row) => row.Envelope is not { } envelope ? row :
        row with { Envelope = envelope with
        {
            Payload = envelope.Payload?.ToArray(), Route = envelope.Route with
            {
                WorkflowInputPayload = envelope.Route.WorkflowInputPayload?.ToArray()
            }
        }};
}
