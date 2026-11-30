# R01 finite multi-pool admission

Question: do detached owner reads and governance proposals preserve whole-request
reservation, partition-wide FIFO and both selected owner fences at the provider
commit? This safety-only abstraction uses two pools of capacity2, H needing X1/Y2,
T needing X1, one Y blocker, two independently closing/checkpointed owners and one
bounded unrelated governance write. No fairness or unbounded progress is claimed.

A release request changes no persisted state until release and all selected
promotions commit together. Reads, preparation, closure, governing CAS and retry
are separate actions. Rejection/read-only replay preserve the current head. A
legitimate grant followed by closure retains its reservation. Reserved units and
tickets are mutable independently of selection, so partial publication is observable.
Ticket identity is abstracted by (pool, generation); concrete GUID/token/occurrence
correspondence is tested in C#. GenerationSafety bounds generations and distinguishes
simultaneously held tickets; this model does not prove an unbounded generation
monotonicity theorem. Mutable capacity, resize operation IDs, debt and crashes are
outside this module. The R01 resize row and existing ResourcePoolResize model cover
that distinct production path.

The exact17 profiles are1 complete safety search,8 source-fault mutations and8
reachability witnesses. Each negative must return native12 for exactly its declared
invariant. A parse failure, timeout or an alternate-path kill is not passing evidence.
NoSecondFence must retain H current, close T after both selections and grant T
unsafely; NoGrantFence and NoQueueFence perturb distinct admission paths.

| Abstract cut | Selected production path | Runtime discriminator |
|---|---|---|
| ReadH/ReadT | ReadAdmissionsAsync and each workflow checkpoint | shared-provider independent actor reads |
| Prepare/Pick/Apply | CanGrant, Grant, PromoteWaiters, ForPromotions | asymmetric second-pool shortage, H/T batch |
| Commit | TryAppendAsync / AppendIfCurrentAsync | fresh head bytes/version before automatic retry |
| Close | independently committed cancellation before governance cleanup | H current, T stale, unchanged governance head |
| UnrelatedWrite | valid separate resize operation | stale governance proposal and preserved winner binding |
| Replay | TicketsFor/Satisfies early return | exact original tuple and both versions unchanged |

Run from a clean resource branch:

```powershell
./scripts/verification/Invoke-ResourceAdmissionQualification.ps1 -Lane Models -OutputDirectory .codex-run/resource-models
./scripts/verification/Invoke-ResourceAdmissionQualification.ps1 -Lane Runtime -OutputDirectory .codex-run/resource-runtime
python scripts/verification/test_resource_admission_controls.py --output .codex-run/resource-controls
```

No automated refinement proof connects this model to C#. Native provider/source
controls and the crosswalk are correspondence evidence within the stated scope.
