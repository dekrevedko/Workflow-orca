## 1. Reproduce the schedule

- [ ] 1.1 Check current DurableOutputObservationTests for an equivalent case. Record the source revision and run the existing fixture as a baseline.
- [ ] 1.2 Add a test-clock hook to capture one callback with its original state and report disposal, read counts and subsequent arms.
- [ ] 1.3 Queue A, wake locally, await arm B, deliver A and assert the new signal stays pending with no extra read or rearm.

## 2. Verify progress and cleanup

- [ ] 2.1 Commit the matching output without another time advance. Assert the returned value, exact read count and timer/subscription cleanup.
- [ ] 2.2 Demonstrate sensitivity with a disposable negative control that forwards the stale callback to B. Confirm the intended assertion fails and keep the control out of product code.
- [ ] 2.3 Repeat the fixture and run the durable engine suite. Record the schedule and results, refresh affected test inventories and track any runtime defect separately.
