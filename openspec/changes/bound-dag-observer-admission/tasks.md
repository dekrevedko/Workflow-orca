## 1. Contract

- [x] 1.1 Review the exact observer capacity contract, internal child fallback, expiry rules and benchmark evidence. Record ownership for the three amended completion-wait requirements and the amended DAG progression requirement, plus the two new requirements. [Contract review](artifacts/contract-approval.md).
- [x] 1.2 Synchronize approved canonical and numbered text and verify its provenance. [Exact synchronization](artifacts/synchronization.json).

## 2. Implementation

- [x] 2.1 Share same-host observations and prove independent cancellation, a wake during recheck, and a new observation arriving during cleanup.
- [x] 2.2 Enforce atomic capacity and expiry on every provider. Expose typed public saturation and bound the shared internal child recheck. Ensure denied registration avoids unrelated unsubscribe or prune work.
- [x] 2.3 Exclude expired relational rows from ordinary mutations and make maintenance bounded and fair past claims and poison. Preserve exact identity checks and first-usable wake races.

## 3. Qualification

- [x] 3.1 Run focused and provider suites, real two-store races and the packed public consumer. Compare independent 0/64 cohorts with the historical uncapped 1/10/100/1,000 data. Record append and lock duration, generated rows, standby claims, reconnect/restart, slow recipients, and an expired backlog across independent host boots. [Qualification](artifacts/qualification.md).
- [x] 3.2 Obtain independent review of the integrated phase, commit it, and describe the measured support envelope in the [readiness guide](../../../docs/production-readiness.md).
