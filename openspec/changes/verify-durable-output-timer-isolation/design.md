## Context

[Bounded observation](../bound-runtime-observation/design.md) gives each pending read a fresh one-shot timer. A local commit can win after the previous timer has queued its callback. Disposal alone cannot prove that callback will never run.

## Goals / Non-Goals

Prove isolation and forward progress through WaitForOutputAsync. Leave production code and the one-second interval unchanged.

## Decisions

Extend ObservationClock in [the durable fixture](../../../tests/OrcaCore.Engine.Durable.Tests/Facade/DurableOutputObservationTests.cs) to hold one due callback and its original state. Start a pending wait. Capture timer A, send a matching local commit hint, and await the next read and arm of B. Check A was disposed. Invoke its saved callback while B is armed. Verify B's signal stays incomplete and the read count stays fixed. A genuine completion must still wake the waiter and release its resources.

Use the existing test clock, read counter, arm channel and bounded watchdog. Inspect the captured signal at delivery and the final read count, so an assertion cannot win a race with a scheduled continuation. Use the subscription baseline for cleanup checks. The preserved oc-c-observer-race experiment supplies the scenario only.

## Risks / Trade-offs

A timer wrapper tied to a specific state type may need updating when the implementation changes. Keep assertions on observable reads and completion as well. Always release held callbacks during teardown.
