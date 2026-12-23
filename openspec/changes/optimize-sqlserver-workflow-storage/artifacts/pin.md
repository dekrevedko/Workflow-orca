# Shared admission and activation

**Withhold.** Combining the shared reservation and activation scalar reduced observed commands from 185 to 151 and trips from about 245 to 211. Linux small pass one exceeded the 10% p95 ceilings for both handle and output. This is a failed screen even if a longer run would change the estimate.

The candidate reuses the exact transaction reservation and activation text, including the negative-result THROW, parameters and marker checks. Sync and async catalog paths still compare the pinned GUID. Exclusive document operations, conversion, backup, repair and the separate DAG check retain their own paths. No transaction or successful result is cached.

All 29 focused Release tests passed with the patch, including held admission, alias exclusion, schema and catalog tests and damaged activation. The deliberate shared lock failure retained native 51000 and the cancellation leg left the pool usable. This does not establish identical deadlines. A single activation timeout now spans the reservation as well. A reservation that blocks for part of five seconds leaves less time for the marker read than the [original split commands](budgets.md). That unresolved boundary independently prevents adoption. Keep the existing code and the earlier timeout finding.

## Comparison

Isolated [patch](pin.patch) SHA-256 9add834ea672378872377f41a546dfaa51efc7fa44dc98e143d906127433dbb4 on [stock](baseline.md). See [per-cell samples](pin.json) and [callers](pin-account.json). Run [compare.py](lab/compare.py) with argument pin to reproduce the relative differences. Positive percentages indicate increases. The [predeclared rule](protocol.md) applies independently to every pass. Each arm verified 120 starts including warmup.

| Placement and pass | Calls | Trips | Handle median | Handle p95 | Output p95 | CPU | Allocated |
|---|---:|---:|---:|---:|---:|---:|---:|
| linux large1 | -18.38% | -13.91% | -4.93% | -1.60% | -1.56% | +2.77% | -1.57% |
| linux large2 | -18.38% | -13.92% | -6.50% | -37.93% | -37.61% | -11.65% | -8.52% |
| linux small1 | -18.38% | -13.92% | -10.55% | +16.54% | +15.11% | -9.64% | +0.46% |
| linux small2 | -18.38% | -13.92% | -5.78% | +0.32% | -0.27% | -11.60% | +0.89% |
| win large1 | -18.38% | -13.88% | +0.68% | -30.89% | -30.59% | -16.67% | +1.33% |
| win large2 | -18.38% | -13.85% | -4.82% | -16.81% | -16.77% | -27.27% | +1.45% |
| win small1 | -18.38% | -13.88% | -6.82% | -17.60% | -17.26% | +9.35% | +2.11% |
| win small2 | -18.38% | -13.88% | -7.36% | -28.37% | -28.23% | -50.00% | +2.54% |
