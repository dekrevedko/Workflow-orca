using System.Diagnostics.Metrics;
using System.Globalization;

namespace OrcaCore.Abstractions.Providers;

// The provider owns one transaction. Apply changes to this transaction's ledger only.
// PostgreSQL projects the relevant rows under lock. The document engines serialize the ledger.
internal sealed class RecoveryLedger
{
    public Dictionary<Guid, FailureEpisode> Episodes { get; set; } = [];
    public Dictionary<Guid, RecoveryReceipt> Receipts { get; set; } = [];
    public List<RecoveryAudit> Audit { get; set; } = [];

    private static DateTimeOffset Stamp(DateTimeOffset at) => new(at.UtcTicks / 10 * 10, TimeSpan.Zero);

    private static string Code(string? code, string fallback) =>
        code is { Length: > 0 and <= 128 } && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? code : fallback;

    internal void Poison(InboxRecord row, DateTimeOffset now, bool undeliverable = false)
    {
        if (row.AcceptanceSequence <= 0 || row.State != InboxRecordState.Poisoned ||
            row.Route is null && row.Envelope?.Route.Kind is InboxRouteKinds.DefinitionFanout or InboxRouteKinds.Subscriptions)
            return;
        var envelope = row.Envelope;
        var reason = Code(row.PoisonCode, "delivery-failure");
        var terminal = undeliverable || reason is DurableInboxPoisonCodes.TargetTerminal or DurableInboxPoisonCodes.FanoutTargetTerminal or DurableInboxPoisonCodes.StartTargetTerminal
            or DurableInboxPoisonCodes.DirectTargetMissing or DurableInboxPoisonCodes.FanoutTargetMissing or DurableInboxPoisonCodes.StartTargetMissing or "original-wait-ended";
        var id = "i/" + row.AcceptanceSequence.ToString(CultureInfo.InvariantCulture);
        Add(new()
        {
            Id = Guid.CreateVersion7(), DeliveryId = id, Generation = row.Generation, Revision = row.Revision,
            DeliveryRevision = row.Revision, Direction = DeadLetterDirection.Inbox,
            EventId = row.EventId.Value, Version = envelope?.EventContractVersion ?? 0,
            Target = row.InstanceId?.Value, FailedAt = Stamp(now), FirstFailureAt = row.FirstFailureAt ?? now,
            Failures = row.HandoffFailureCount, Attempts = row.HandoffFailureCount,
            Order = row.AcceptanceSequence, Reason = reason, ClosureOnly = terminal || row.InstanceId is null ||
                row.BindingDigest is null && row.MatchedWaitId is null || envelope?.PayloadSchemaDigest is null,
            Detail = row.PoisonDetail, Payload = envelope?.Payload?.ToArray(), Fingerprint = row.EnvelopeFingerprint,
            Binding = row.BindingDigest, WaitId = row.MatchedWaitId?.ToString(), WaitSequence = row.MatchedWaitSequence,
            Contract = envelope?.EventName, Schema = envelope?.PayloadSchemaDigest, Route = row.Route?.Kind,
            Correlation = envelope?.CorrelationId.Value, Cause = envelope?.CausationEventId?.Value
        });
    }

    internal void Poison(OutboxWrite write, Guid producer, string code, string? detail, DateTimeOffset now)
    {
        if (write.Kind != OutboxKinds.WorkflowEvent) return;
        Add(new()
        {
            Id = Guid.CreateVersion7(), DeliveryId = "o/" + write.OutboxRecordId.Value.ToString("N"),
            Publication = write.OutboxRecordId.Value, Producer = producer, FailedAt = Stamp(now),
            Revision = Math.Max(1, write.DispatchAttempt), DeliveryRevision = write.DispatchAttempt,
            FirstFailureAt = write.FirstFailureAt ?? now, Reason = Code(code, "publication-failure"),
            EventId = write.EventIdentity ?? "", Version = write.EventVersion, Generation = write.Generation,
            Direction = DeadLetterDirection.Outbox, Failures = write.FailureCount, Attempts = write.DispatchAttempt,
            Limit = write.FailureLimit, Destination = write.Destination, MayHaveSent = write.MayHaveSent,
            ClosureOnly = code == RecoveryRules.MaterializationFailed || string.IsNullOrWhiteSpace(write.Destination) || write.EventIdentity is null ||
                write.WorkerWriterKey is null || write.ContentDigest is null,
            Fingerprint = write.ContentDigest, Binding = write.WorkerWriterKey,
            Detail = detail, Payload = write.Payload.ToArray()
        });
    }

    private void Add(FailureEpisode item)
    {
        var prior = Episodes.Values.FirstOrDefault(e => e.DeliveryId == item.DeliveryId && e.Generation == item.Generation);
        if (prior is not null)
        {
            if (item.ClosureOnly) Restrict(prior);
            return;
        }
        Episodes.Add(item.Id, item);
        Audit.Add(new(Guid.CreateVersion7(), Guid.Empty, item.FailedAt, "provider", "poison", item.Id,
            item.DeliveryId, null, item.Revision, "Open", item.Reason));
    }

    internal void Retire(Guid instance, DateTimeOffset now)
    {
        foreach (var entry in Episodes.Values.Where(e => e.Target == instance).ToArray()) Restrict(entry, now, terminal: true);
    }

    // Binding a separate start or a new wait changes the operator's observation,
    // even when the failed root itself remains poisoned and unbound.
    internal void BindingChanged(Guid id, DateTimeOffset now)
    {
        var episode = Episodes[id];
        if (episode.Status != DeadLetterStatus.Open || episode.Target is not null) return;
        Episodes[id] = episode with { Revision = checked(episode.Revision + 1) };
        Audit.Add(new(Guid.CreateVersion7(), Guid.Empty, now, "provider", "binding", id, episode.DeliveryId,
            episode.Revision, episode.Revision + 1, "Changed", null));
    }

    internal void RetireWait(Guid id, DateTimeOffset now)
    {
        if (Episodes.TryGetValue(id, out var episode)) Restrict(episode, now);
    }

    private void Restrict(FailureEpisode item, DateTimeOffset? now = null, bool terminal = false)
    {
        if (item.Status != DeadLetterStatus.Open || item.ClosureOnly && !terminal) return;
        Episodes[item.Id] = item with { ClosureOnly = true, Revision = checked(item.Revision + 1) };
        Audit.Add(new(Guid.CreateVersion7(), Guid.Empty, now ?? item.FailedAt, "provider", "retire", item.Id,
            item.DeliveryId, item.Revision, item.Revision + 1, "Undeliverable", null));
    }

    internal bool Protects(Guid instance) => Episodes.Values.Any(e =>
        e.Status == DeadLetterStatus.Open && (e.Target == instance || e.Producer == instance));

    internal RecoveryResponse Execute(RecoveryRequest request, Guid store, DateTimeOffset now,
        Func<FailureEpisode, RepairDecision> repair)
    {
        var command = request.Command;
        var action = command is not null ? request.Redrive ? "redrive" : "resolve" :
            request.Page is not null ? "query" : request.Protected ? "inspect" : "get";
        RecoveryResponse Finish(DeadLetterResult result, DeadLetter[]? records = null, bool replay = false)
        {
            var denied = result.Outcome == DeadLetterOutcome.Denied;
            Audit.Add(new(Guid.CreateVersion7(), request.RequestId, now, request.Actor, action,
                denied ? null : request.EpisodeId, denied ? null : command?.DeliveryId,
                denied ? null : command?.ExpectedRevision, result.Revision,
                replay ? "replay-" + result.Outcome : result.Outcome.ToString(), denied ? null : command?.Reason, store));
            return new(result, records);
        }

        if (!request.Authorized || request.Scope != store || store == Guid.Empty ||
            command is not null && command.Store != store)
            return Finish(new(DeadLetterOutcome.Denied, null));

        if (command is not null && Receipts.TryGetValue(request.RequestId, out var previous))
            return Finish(previous.Actor == request.Actor && previous.Redrive == request.Redrive && previous.Command == command
                ? previous.Result : new(DeadLetterOutcome.Conflict, null), replay: true);

        if (request.Page is { } page)
        {
            var records = Episodes.Values.Where(e =>
                    (page.Direction is null || e.Direction == page.Direction) &&
                    (page.Status is null || e.Status == page.Status) &&
                    (page.Reason is null || e.Reason == page.Reason) &&
                    (page.Version is null || e.Version == page.Version) &&
                    (page.Target is null || e.Target == page.Target) &&
                    (page.EventId is null || e.EventId == page.EventId) &&
                    (page.AfterTime is null || e.FailedAt > page.AfterTime ||
                        e.FailedAt == page.AfterTime && e.Id.CompareTo(page.AfterId!.Value) > 0))
                .OrderBy(e => e.FailedAt).ThenBy(e => e.Id).Take(page.Limit + 1)
                .Select(e => e.View(store, false)).ToArray();
            var pageResult = Finish(new(DeadLetterOutcome.Read, null), records);
            return page.AfterId is null && !PartialSelection
                ? pageResult with { Statistics = Statistics(now).ToArray() }
                : pageResult;
        }

        var episode = Episodes.GetValueOrDefault(request.EpisodeId ?? Guid.Empty);
        if (command is null)
            return Finish(new(DeadLetterOutcome.Read, episode?.Revision),
                episode is null ? [] : [episode.View(store, request.Protected)]);

        var result = new DeadLetterResult(DeadLetterOutcome.Conflict, null);
        if (episode is { Status: DeadLetterStatus.Open } && command.DeliveryId == episode.DeliveryId &&
            command.Generation == episode.Generation && command.ExpectedRevision == episode.Revision)
        {
            var decision = request.Redrive && episode.ClosureOnly ? RepairDecision.Ineligible : repair(episode);
            if (decision == RepairDecision.Applied)
            {
                var next = episode with
                {
                    Revision = episode.Revision + 1, ClosedAt = now, Resolution = command.Reason,
                    Status = request.Redrive ? DeadLetterStatus.Redriven : DeadLetterStatus.Resolved,
                    SafetyReference = request.Redrive ? request.Evidence?.Reference : null,
                    SafetyUntil = request.Redrive ? request.Evidence?.ValidUntil : null
                };
                Episodes[episode.Id] = next;
                result = new(request.Redrive ? DeadLetterOutcome.Redriven : DeadLetterOutcome.Resolved, next.Revision);
            }
            else result = new(decision switch
            {
                RepairDecision.Full => DeadLetterOutcome.Full,
                RepairDecision.Busy => DeadLetterOutcome.Busy,
                RepairDecision.Unsafe => DeadLetterOutcome.Unsafe,
                RepairDecision.Ineligible => DeadLetterOutcome.Ineligible,
                _ => DeadLetterOutcome.Conflict
            }, episode.Revision);
        }
        Receipts.Add(request.RequestId, new(request.RequestId, request.Actor, request.Redrive, command, result));
        return Finish(result);
    }

    internal bool PartialSelection { get; init; }

    private static readonly Meter Meter = new("OrcaCore.Provider.Abstractions");
    private static readonly Gauge<long> Count = Meter.CreateGauge<long>("orca.deadletter.count", "{episodes}");
    private static readonly Gauge<double> Age = Meter.CreateGauge<double>("orca.deadletter.oldest_age", "s");

    private IEnumerable<RecoveryStatistic> Statistics(DateTimeOffset now)
    {
        var totals = Episodes.Values.GroupBy(e => (e.Direction, e.Status, Category(e.Reason)))
            .ToDictionary(g => g.Key, g => (Count: g.LongCount(), Oldest: (DateTimeOffset?)g.Min(e => e.FailedAt)));
        foreach (var direction in Enum.GetValues<DeadLetterDirection>())
        foreach (var status in Enum.GetValues<DeadLetterStatus>())
        foreach (var reason in new[] { "destination", "terminal", "unsafe", "failure" })
        {
            var group = totals.GetValueOrDefault((direction, status, reason));
            yield return new(direction, status, group.Count, group.Oldest, now, reason);
        }

        static string Category(string reason) => reason switch
        {
            "changed-destination" => "destination",
            "resend-not-safe" => "unsafe",
            DurableInboxPoisonCodes.TargetTerminal or DurableInboxPoisonCodes.FanoutTargetTerminal or
                "wait-replaced" => "terminal",
            _ => "failure"
        };
    }

    internal static void Observe(DeadLetterDirection direction, DeadLetterStatus status, long count,
        DateTimeOffset? oldest, DateTimeOffset now, string reason = "failure")
    {
        var tags = new KeyValuePair<string, object?>[]
        {
            new("direction", direction.ToString()), new("status", status.ToString()), new("reason", reason)
        };
        try
        {
            Count.Record(count, tags);
            Age.Record(Math.Max(0, (now - (oldest ?? now)).TotalSeconds), tags);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            // A host listener cannot change a committed command or deny access to a committed read.
        }
    }
}
