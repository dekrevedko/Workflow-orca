# G05 design review

Astra 6.2 approved design SHA-256
`c4ad34e2224de9ed9cc28e49cbbc85881bef5f576658eb94832c413dc23054d8`
on 2026-12-05. Same-authoring-session technical review.

Canonical durable-persistence-and-outbox sections 49–51 support recipient identity,
live-claim retention, expiry/prune and preservation of business work. The missing
composition is a native provider schedule; it requires no new finite model or
public subscription-ID reuse promise.

Use explicit B recipient selectors; the existing WakeRun helper is bound to A.
Require distinct actual V2/V3/V4 notice IDs. The stale settle calls address A's
removed V2 notice; existing tests establish same-record attempt fencing. Delayed
unsubscribe returns no Boolean, so prove its isolation through B's active lease,
unchanged V3 claim/attempt/payload and a fresh B wake at V4 after acknowledgement.
Cross the actual claim-expiry time with the native test clock and validate the
complete notice coordinates and actual child-start identities. Retained poison
remains an existing separate flank.
