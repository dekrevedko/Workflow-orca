# Canonical review and baseline evidence

The execution, contract and distributed systems reviewers independently requested changes
on tree `75dbeff327a3bae7a7bc34aa68081fc5ba417df0`. All three approved revised tree
`53d15e3ae3f5e83e0a87243414fdf50f2083f0d6` before engine implementation.

| Review | Required correction | Disposition |
|---|---|---|
| Execution | A cancelled step could fail at recovery. A retry could expire while waiting for capacity. | CR-030 and DR-019 put the workflow deadline above pending cancellation and put cancellation above an unelected step timeout. AC-653 starts the budget at dispatch. |
| Distributed ownership | Mutants could be masked by boot or intent checks. A pre-entry crash need not produce an effect. | Isolate epoch from boot. Remove the complete control gate in the negative test. DU-056 and AC-650 cover absence of entry. |
| Contract | A one-second pump cannot guarantee takeover of a 30-second grant. | DR-AC-003 distinguishes clean release and expiry discovery. Document 11 separates provider time, reader renewal and activity renewal. |

The execution and contract reviewers independently approved the final private port
matrix at `e35277023280e7b00ba9e756f7dfe8a8d05c88ce` after the contract reviewer
required explicit repository and durable-runtime friend rules. AC-653's restart and
skew checks belong to the provider slice. No public declaration or package edge changed.

The baseline legal transition test failed for pending cancellation to workflow timeout.
Three ephemeral controls failed for a blocked body and shutdown deadline. One durable
deadline control failed at time six while the time-five control passed. Three provider
claim controls failed for expiry at equality and unfenced scheduling. These are distinct
from the proof schedules in the [verification plan](contract-amendment.md). The reviews
cover the contract and plan. Source correctness and deployment remain separate checks.
