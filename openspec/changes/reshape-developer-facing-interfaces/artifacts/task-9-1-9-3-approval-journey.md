# Tasks 9.1 and 9.3 executable approval journey

The [durable sample host](../../../../samples/OrcaCore.SampleHost/README.md)
stages an independently declared typed definition with `AddWorkflow`,
resolves its exact reference and starts through the public facade. Each
workflow sets an absolute completion deadline, waits on the typed approval
descriptor, publishes a typed result and ends with the fixed approved outcome.
The caller awaits both typed outputs through `start.WaitForOutputAsync(token)`.
The shell command verifies delivery through the public application dispatcher.

The first order reaches the approval wait after using the pool's only ticket
to protect preparation. The second order completes and dispatches before any approval is
sent to the first. The two workflows verify release at the end of the
preparation scope, before the later event wait. Application code uses no
provider or raw protocol calls.

The [ephemeral example](../../../../samples/OrcaCore.Examples/ExampleRunner.cs)
retains the explicit typed start-to-output composition and fixed outcome.
[AC-317](task-9-1-in-memory-startup-diagnostic.md) separately covers the
startup warning for in-memory use outside development and test environments.
The durable sample stores state and simulated dispatch receipt for the life
of its process.
