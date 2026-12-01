# R07 model input correspondence successor

The clean Models entrypoint at a06548f0 completed the21 resize profiles, then
correctly refused combined qualification: the generic resize capture does not
include `.github/workflows/lease-confirmation-race.yml`. R07 had incorrectly
required that dedicated workflow in both modules. Its bytes were already pinned
and present in the full Git index. No qualification receipt was produced.

Astra6.2 formal review approved this narrow design: keep the generic runner and
its trusted regions byte-identical. Pin an explicit moduleSpecificInputs map in
the R07 model inventory assigning that workflow only to LeaseConfirmationRace.
OrcaCore.slnx stays the only runtime-only input. Authenticate the exact map,
disjoint roles, static membership and full-Git/working hashes before either suite.
Both suites still require the shared resource-governance workflow and all their
own module/profile/config files. Every emitted path remains checked against the
complete committed Git index and working bytes, including incidental extra paths.
Per-module receipts emit role metadata and exact required/captured path counts.

The maintained model capture harness adds four read-only rejection probes over
the actual two-module output: shared workflow missing from each, dedicated
workflow missing from confirmation, and an unreviewed role reassignment. No fake
model execution or model-refinement claim is supplied by these function checks.
The existing23 runtime harness probes still pass with the new preflight roles.

Original a065 clean Runtime96+wire3 and its23 rejection probes passed. Controls
remain attributed to that exact commit. Two actual clean damaged-candidate
entrypoints reject a weakened second CFG and provider reassignment. Their old
source identity remains explicit; repeat them on the corrected commit.

After the focused implementation review/commit, freshly execute both36 model
profiles and clean current runtime/control entrypoints, then obtain combined
R07 evidence review. No product/model behavior, public API or historical approval
changes. R08 installed SQL and actual-final-head hosted gates remain separate.
