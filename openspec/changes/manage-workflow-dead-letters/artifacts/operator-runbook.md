# Handling one failed workflow delivery

## Enable the operator host

Use the advanced provider package on a Durable operator host. Supply a scoped implementation of `IDeadLetterAuthorization` and resolve `IWorkflowDeadLetterStore` within that scope. The default configuration denies every operation. The Ephemeral engine does not register these services. A normal workflow handle and the event ingress cannot perform administrative actions.

1. Authenticate the caller. Resolve the store from trusted configuration. Verify its incarnation against the GUID supplied to `AuthorizeAsync`. Bind the actor to the authenticated principal and check the requested permission and episode on every call, including retries. A cursor or a request ID confers no rights. Unauthorized queries and lookups throw `UnauthorizedAccessException`. Commands return `Denied`.
2. Grant `Metadata` first. Keep `Protected`, `Resolve` and `Redrive` separate. The protected read requires both metadata and protected access. Isolate that host and keep event payloads, exception details, transport credentials and customer data out of logs and command reasons.
3. Set a positive `WorkflowEventFailureLimit` on publishing hosts. The default is five. Verify each `IDestinationBoundWorkflowEventDispatcher` identifies one immutable destination. Keep names stable and free of secrets. A replacement cannot invent the destination of an older publication.
4. Check the catalog, installed readers, worker versions, destination and store incarnation before enabling any writes. An unsupported version waiting for an eligible worker is a deployment issue. Do not poison it to force progress.

## Inspect and decide

Query open records with an optional EventId, target, version, reason or direction filter. Page sizes range from 1 through 100. Keep the original filters, actor and store when following a cursor. Restart the query if those change. A single EventId can have a reply, several observers and multiple generations. Identify the specific delivery and generation. Inspect the original subscription or exclusive wait and the downstream business receipt.

The following code assumes a scoped, authorized store and an already selected episode. Keep the prepared command with the operator decision before submitting it.

```csharp
var item = await store.GetAsync(episodeId, includeProtected: false, token: ct)
    ?? throw new InvalidOperationException("The episode is unavailable.");
if (item.Status != DeadLetterStatus.Open)
    throw new InvalidOperationException("The episode has already been handled.");
var command = new DeadLetterCommand(Guid.NewGuid(), item.Store, item.Id, item.DeliveryId,
    item.Generation, item.Revision, "Payment receipt reconciled under case 427");
```

- To close a reconciled obligation, call `await store.ResolveAsync(command, ct)`. This preserves the original failure, history and receipt. It leaves siblings, independent starts and the producer outcome alone.
- To schedule another attempt, call `await store.RedriveAsync(command, ct)`. Verify the original destination and unchanged content first. A successful command schedules work. Check subsequent settlement separately.
- After an ambiguous acknowledgement, repeat the exact same action and command as the same actor. A changed reason, actor, action or delivery cannot reuse the key. A new decision requires a fresh inspection and request ID.
- On `Conflict` reread the episode. For `Busy` or `Full` wait for the owner or capacity and reassess. For `Denied` check authorization and scope. For `Unsafe` reconcile downstream. For `Ineligible` inspect the original binding, generation and lifetime. Never retarget the delivery. A corrected business event needs its own identity and causation link.
- An unbound reply, lost exclusive occurrence, missing original assignment, ended subscription, missing destination proof or unverifiable payload can require resolution only. A new wait sharing a correlation does not take over a failed exclusive delivery. A live subscription can span multiple waits.

## Transport and monitoring

Acknowledge broker delivery after `Accepted` or `Duplicate`. Reuse the original EventId and bytes after an uncertain acknowledgement. A transport failure before acceptance remains the adapter's responsibility. Keep a separate business idempotency key when different event IDs could represent the same payment.

Before resending a possibly sent publication, have the authorization implementation independently verify an unexpired `DeadLetterResendEvidence` for that episode and destination. Require either downstream deduplication covering delayed sends, or proof of no prior effect with all older senders fenced. A negative lookup by itself is insufficient. The latter authorization allows a single new send entry. Unknown outcomes require renewed reconciliation. Record the downstream evidence reference in the case record.

Schedule an authorized first-page query per store. Scrape `orca.deadletter.count` and `orca.deadletter.oldest_age` with direction, status and bounded reason labels. A fresh first page updates all 24 combinations including empty buckets. Use separate monitored host resources per store. Watch the freshness of the poll itself. Alert on growing open counts, oldest age above the service objective, repeated unsafe sends and absent compatible workers. Choose thresholds from measured traffic. Keep open failure episodes distinct from ordinary pending work.

Retain audit and command receipts after delivery cleanup. Include the source store incarnation when exporting provider-generated poison, binding and retirement records, which rely on their physical store for scope. Every operator call records its store. Monitor table or document growth, backup time and restore time. Even an empty inspection writes an audit entry. Restrict access to backups and retain shared payloads until all delivery, legal and audit obligations are satisfied.

## Cutover and rollback

Use a fresh schema for these unreleased formats. Stop old writers and drain their work or arrange a separately verified migration. Validate the migration journal, catalog digests and required constraints before admitting traffic. In a rehearsal, retain a failed delivery, restart with another compatible host, page it, repeat one decision after losing the reply and verify one receipt, original membership and preserved audit. Test refusal against a mismatched format. Start with read access, then enable individual commands.

During rollback revoke command permissions, stop the new writers and retain the store and compatible reader for investigation. Check that a previously allowed request is now denied and that a metadata-only operator can still find the open episode. Before any new-format write, traffic can return to the preserved old store after reconciling accepted events. Once new-format writes exist, roll forward or use a separately verified migration. Never attach the old binary to the new store or recreate unresolved events with fresh IDs. InMemory loses evidence with its provider and is suitable only for process-local exercises.
