# RC2 PostgreSQL continuation claim rebuild

**Unpublished.** [The previous candidate](../continuations/README.md) passed
both reference endurance runs but missed retry deadlines under 16 concurrent
invoices. The [load driver](https://github.com/dekrevedko/Workflow-orca/tree/7ef9c7fc8802b05e97c1a8806e88d2eae158ff94/eng/qualification/BusinessWorkflows)
and [failure records](../continuations/load-investigation.json) identify those trials.

A new PostgreSQL regression submitted 101 continuation signals for one
instance and one each for two others. A claim capped at 100 used to omit
both other instances. The provider now ranks eligible signals per instance,
giving each instance a turn before duplicates. The live-worker exclusion,
claim count, five-second step timeout and original workflow inputs remain
unchanged. In focused source replays Durable and DAG each finished three
32-invoice stages at concurrency 16, then 32 serial invoices and a ledger
check. Those replays used project references.

## Hosted archive

[Build identity](build.json) and [checksums](SHA256SUMS) pin the twelve
packages from [hosted CI](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384548321).
The [test reports](trx.json) record 3,186 passes, eight unexecuted tests
and zero failures. [Six native profiles](native.json) on Windows and Ubuntu
ran 392 cases. [Engine verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384553619)
and [Lean DAG verification](https://github.com/dekrevedko/Workflow-orca/actions/runs/50384558454)
passed. Only the hosted archive is eligible for the following trials.
Local builds produced different package and DLL hashes.

## Qualification pending

Repeat the operations, concurrency, reference and extended trials on these bytes.
