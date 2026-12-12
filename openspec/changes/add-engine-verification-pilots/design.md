## Context

Master already contains models for the two ownership protocols and compiled regression tests. The current DAG Lean work and provider fault qualification have separate owners. See verification/tla/README.md and the provider continuation lease certification.

## Goals / Non-Goals

Generate histories against production code and measure strict Coyote compatibility. Limit the first slice to one ephemeral key, one retained in-memory outbox record and two lane submissions. Exclude DAG, real database fault injection, release sign-off and new product contracts.

## Decisions

- Start each protocol from an existing TLC profile and its mutation. A model trace suggests a concrete schedule. Only a compiled test establishes implementation evidence.
- Compare each operation with a small reference state. Keep the existing deterministic examples. Capture the FsCheck seed, size and reduced history on failure.
- Use standalone projects outside the solution. Two ephemeral probes use the existing friend assembly name with separate output directories. Rewrite copies in fresh scratch only.
- Require Coyote to reproduce a known race before exploring the real lane. Keep strict concurrency control enabled. Defer CI until repeated runs demonstrate a stable budget and replay.

## Risks / Trade-offs

TLC is bounded. A generated history omits real database and process faults. A controlled lane run cannot rule out unobserved channel schedules. Record unsupported calls as limits. Preserve a reduced regression before proposing runtime changes separately.
