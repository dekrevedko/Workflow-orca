## Why

Durable wait matching replaces the inbound occurrence time with match time and
drops original causation before the resumed StepContext. Dynamic typed waits also
lose their awaited payload binding after reload, and positive retry backoff can
leave a pending resume after its fiber reference was cleared. These are runtime
conformance and persistence changes, not only verification work.

## What Changes

- Carry original inbound occurrence and nullable causation independently of match
  fact time/command identity through both writers, replay and pending checkpoints.
- Persist an awaited nominal payload-type verifier on the exact owned wait
  obligation. Recover it through the execution envelope without scanning, reverse
  type loading, a new public registration API or changes to wire routing identity.
- Require strict durable payload materialization after restart. Structural waits
  may use their trusted authored descriptor; dynamic waits use their persisted
  verifier. Payloadless and missing/unknown bindings cannot authorize typed bytes.
- **BREAKING:** legacy dynamic active/pending waits without a provable payload
  binding cannot safely materialize typed payloads in the new reader. Drain them
  with the compatible old build before upgrade; no rolling/mixed-version or CLR
  rename materialization compatibility is claimed. Explicit wire identity remains
  unchanged. Legacy original cause/time uses deterministic null/match-time fallback.
- Consume the exact prior resume atomically with positive-backoff retry parking;
  ordinary structural Delay keeps its pending context.
- Add deterministic value/codec/one-use tests, four explicit PostgreSQL/SQL Server
  cold-process schedules, source-removal controls and exact qualification records.
- State API/behavior and review provenance accurately in prerelease/coverage
  records. Session-agent technical reviews are not external owner signoff.

## Capabilities

### New Capabilities

- `durable-resume-metadata`: Original metadata preservation, strict nominal payload
  binding, retry consumption and explicit legacy/review/qualification boundaries.

### Modified Capabilities

None. Existing shared step, wire identity and compatible materialization contracts
remain authoritative; this focused capability specifies durable conformance and
legacy behavior without changing routing identity or promising generic descriptor
instance reconstruction.

## Impact

Engine.Durable matching, pending state, loader, driver and retry commit path;
Runtime.Protocol matched facts/execution obligations; Provider.Abstractions pending
checkpoint members; internal shared EventEnvelope construction/materialization.
Public persisted DTOs gain optional members; existing constructors remain.
No new provider SQL columns/migrations, public envelope member, dependency or
resource/DAG feature is proposed. JSON persistence and exact package/API baselines
must be qualified. New readers/writers require matching application/runtime type
identity; older readers do not gain the new guarantees. D01 G1/G2 require Astra
technical review before product source, and actual old bytes are captured first.
