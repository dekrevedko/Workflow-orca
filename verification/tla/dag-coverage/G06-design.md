# G06 — installed public relational cold recovery

Design candidate: one fixed two-node graph, two start keys, three graceful fresh
application processes per provider. PostgreSQL is the production target; SQL
Server is experimental. This verifies graceful cold recovery, not forced crash,
physical exactly-once execution or database-process restart.

Create a separate maintained package fixture with PackageReference only. It may
use public OrcaCore/DAG/hosting/provider APIs and Microsoft hosting APIs, with no
ProjectReference, friend access, TestSupport or direct provider-store inspection.
Use the same compiled consumer and fixed workflow/DAG definition IDs/version for
all phases. A producer waits on a public event correlated uniquely per run and
returns input + 1; a dependent maps that typed output and returns another + 1.

1. Seed two fresh runs (success input 40 and distinct cancellation input/key).
   Require Accepted/WasExisting=false, producer child identity and dependent
   pending without child. Through the public workflow definition/instance handle,
   observe Waiting plus the exact wait ID/contract/correlation. Save both full
   public snapshots and waits. Stop hosted services cleanly; parent observes exit.
2. In a fresh PID, register identical definitions and reopen both runs. Compare
   stable IDs/binding/waits BEFORE any action. Exact same-key/input replay returns
   Accepted/WasExisting=true and the same RunId. Same typed divergent input 99
   returns DagStartResult.Conflict with the key, matching definition coordinates
   and differing input fingerprints; RunInputConflict is a different boundary.
   Resume only the success child with one public Direct ingress event; require
   Accepted, terminal Succeeded and typed node outputs 41/42. Request public DAG
   cancellation on the other waiting run; require Cancelled, original child ID,
   no child for the pending dependent and unavailable cancelled outputs. Save
   closed snapshots/results. Stop and observe exit before the next process.
3. In another fresh PID, reopen both terminal runs and compare full public closed
   snapshots and typed results to phase 2. No event/start/cancel redelivery is
   needed in this read phase. Parent validates unique actual PIDs, successful
   native exits and the complete journey.

Use the existing exact twelve-package feed builder. Review a freshly captured
package-source-provenance successor before qualification; only the reviewed
Durable.Hosting source changes should alter its package record. Keep predecessor
evidence immutable. Restore the fixture in an external temporary directory with
a fresh external NuGet cache, source mapping and exact package versions; bind all
resolved product libraries to feed payloads and actual loaded assemblies. Derive
the resolved set rather than reusing an unrelated eight-package expectation.

Each phase receipt binds provider/database route digest, journey nonce, both run
IDs, previous receipt SHA, consumer SHA, loaded product libraries and actual PID.
The parent independently records launch PID/exit and hashes. Test negative
classification for a substituted provider/nonce and a reused/forged cold receipt;
no banner-only or method-name-only execution credit. Preserve explicit limits.

Design, fixture, orchestration, provenance maintenance and actual evidence require
Astra 6.2 reviews. CI automation/exact final source is G07/G08. No publication to
NuGet or preview-version release is part of this case.
