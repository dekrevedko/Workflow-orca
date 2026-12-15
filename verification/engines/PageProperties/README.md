# Checkpoint discovery

Run the [durable checks](../../lean/Invoke-DurableChecks.ps1) after building Lean.
The generated cases call LeaseCheckpointReader with the same immutable store,
a foreign delegate and a matching delegate returning reversed, sparse pages.
They compare owner and version, including terminal candidates, count reads,
check cancellation and require a swapped identity to fail. The PostgreSQL
[storage check](../StorageProperties/README.md) compares the complete serialized
scalar and batch records for 259 candidate IDs on a stable database.

[Pages.lean](../../lean/Orca/Pages.lean) proves order and identity for arbitrary
page splits when each page agrees with the scalar lookup on its candidate IDs.
There is no global snapshot guarantee across pages. [PageScan](../../tla/PageScan/PageScan.tla)
models two owners, independently read revisions and one replacement each.
Run scripts/verification/Invoke-TlaModelCheck.ps1 with -ModelDirectory
verification/tla/PageScan and -ModuleName PageScan. MixedPages demonstrates
a mixed read. FreshRelease requires a revision guard when publishing from the
cached observation. NoFence must violate it. The model checks the guard
contract independently of the provider implementation.
