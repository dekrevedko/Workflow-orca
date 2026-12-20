# Track a Kubernetes Job from a durable workflow

A batch operator needs to know when an external job finishes, even if the workflow worker changes while the job is running. This companion submits a Kubernetes Job and matches the resulting report to the original request.

## Follow the handoff

1. The worker records the submitted Job identity with the operation and protection token.
2. A separate ingress host accepts a report. The workflow checks the Job identity before using the reported result.
3. PostgreSQL keeps the workflow state available across host replacement.

[Read the host and workflow](Program.cs) · [Run in a disposable cluster](../../eng/qualification/KubernetesCompanion/README.md)

The runner needs a Kubernetes context with namespace and Job permissions, a disposable PostgreSQL database and the .NET SDK. It creates real cluster resources. For a local example without a cluster, try [proof of delivery](../OrcaCore.Examples/RealWorld/delivery-proof/README.md).
