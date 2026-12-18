---
_layout: landing
title: OrcaCore documentation
---

<div class="orca-intro">
  <span class="orca-label">ORCACORE &nbsp; / &nbsp; .NET 10</span>
  <h1>Workflows that run<br>inside your application.</h1>
  <p>Write typed workflows in C#. Keep short-lived work in memory or persist progress in PostgreSQL so another worker can resume it.</p>
  <a class="btn btn-primary" href="guides/quickstart.md">Run your first workflow →</a>
  <a class="btn btn-outline-secondary" href="api/index.md">Browse the API</a>
</div>

## Choose your starting point

| Goal | Guide | What you’ll see |
| --- | --- | --- |
| Install the published prerelease | [RC1 installation](guides/preview.md) | A .NET 10 project with pinned packages |
| Try the source examples | [Counter, parallel branches and DAGs](guides/examples.md) | Typed output, ordered results and dependencies |
| Recover after a worker stops | [Durable workflows](guides/durable.md) | Persisted progress and idempotent effects |
| Investigate a stuck run | [Troubleshooting](guides/troubleshooting.md) | How to check waits, ownership and shutdown |

## Before you deploy

**[1.0.0-rc.1](guides/candidate.md) is published as a prerelease.** Stable 1.0.0 is pending. Qualify access, alerting, recovery and failover in your own deployment.
The API reference follows the documentation source revision. Check the
[support matrix](guides/compatibility.md), [operator procedures](guides/operations.md)
and [verification guide](guides/verification.md) before deploying.

[Source on GitHub](https://github.com/dekrevedko/Workflow-orca) · [Community wiki](https://github.com/dekrevedko/Workflow-orca/wiki)
