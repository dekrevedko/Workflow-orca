# Delayed callback regression

Baseline 9983b554 contained ten DurableOutputObservationTests cases.
They covered slow reads, hints and timer progression without holding an
already queued callback past disposal. All ten passed.

On the phase 23 worktree the new case captured callback A with its original
state. An injected matching local hint woke the caller. The clock observed
A disposed and B armed. Delivery of A left B pending at two reads and two
arms. A remote commit and an injected matching local hint returned 42 at three
reads without a further clock advance. Timer disposal and the subscription
baseline were checked.

A disposable MSBuild substitution invoked the callback with Current.Signal
instead of the captured state. Running that assembly in a copy of the
complete test output failed at "Stale callback signalled the next round".
An earlier incomplete test output lacked dependencies and was discarded as
harness failure. Five normal fixture runs passed all eleven cases. The
Release durable suite passed 321 tests and its TRX matched the G07 registry.
No runtime defect was observed.
