# Contract catalog implementation review

Two independent reviewers examined the changes relative to 9ee9ec1d. The first review identified dynamic declarations that could outlive a lost wait, insufficient proof at match and resume, missing pre-Init and late terminal checks and missing local mismatch diagnostics. A follow-up found a provisional Ephemeral registration that could survive cancellation. Dynamic reader reservations now publish after append or successful local publication, and all providers bind a new reader inside the wait transaction. Both reviewers approved their fixes on reinspection.

The second reviewer found that definition-less callback matching could bypass validation and that a signal-only Ephemeral wait could accept an unregistered typed message. The callback now validates the captured wait and catalog without executing a workflow. Ephemeral requires the concrete reader before accepting a typed event. A test retries the same event ID after installing the reader.

## Verification

Release runs on .NET SDK 10.0.403 during implementation included these independent checks. Counts overlap and are not a total.

| Scope | Result |
| --- | --- |
| Ephemeral engine | 724 passed including provisional accept/abort, early delivery and signal-only routing. |
| Durable engine | 369 passed including static, dynamic and historical proof controls. |
| CurrentSurface integration | 146 passed, including #82, #83, #114, #124, registration parity, callback and ownership regressions. |
| Dispatcher, lifecycle and readiness | 34 passed with relational lifecycle scenarios. Follow-up InMemory and hosting rerun after callback verification passed 24. |
| DAG focused | 18 passed including malformed output, plan and child role controls. |
| Provider atomicity | 15 passed, including forced rollback of dynamic declarations with real stores. |
| Shared contracts | 10 compiler manifest tests and 46 isolated metadata cases passed. |

See the separate provider and manifest reports for environment, measured costs and qualification limits. Runs reflect successive working-tree revisions. The first combined Core run also exposed an outdated internal constructor assertion, an oversized facade and the missing acceptance tags for the following changes. The constructor now includes the digest parameter and late validation has a separate source file. Acceptance tags are supplied only with their tests.
