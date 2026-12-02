# R07 latest-head/read-cut tests-only design review

All three Astra6.2 peers approve exact design
e48411688f4775e8bb6210b823a6c66d974f8985037aae9e075efda9fc57069a
after the a537833e quarantine-age checkpoint. Two schedules across three selected
providers add six native rows, current30 to36. No production repair, new model,
legacy replay policy, whole-R07 or final hosted qualification is approved here.

Implementation clarifications from the review:
- Governance records have no separate record ID. Bind partition+Sequence,
  FormatId, checksum, payload and actual head version.
- Create a genuine resize B after A on the same pool. Current state must differ
  from A's saved Applied response. Check the entire saved response and Conflict's
  attempted/recorded facts, with no query/replay append.
- Attribute all actual G/W/proof observations to their query. A correct later G
  observation is permitted; one sample or a stale review mark is not a public
  eligibility rule. Always require observed-W phase/original immutable group.
- Retain actual returned objects and reserialize them after fresh reads to prove
  detachment. Foreign-group controls need a cut where B's distinct tuples are
  actually visible. Do not credit a legitimate G refetch as a product fault.
- Await native pool sampling before the test pause, outside provider locks/turns;
  release both gates and join both query tasks in finally. The explicit holder
  release is controlled fixture work, not a safe-stop inference or product action.
- Record exact business errors/inner causes and separate query, physical audit,
  and fixture restore counters. Existing provider physical damage cases remain
  separate identities inside the inherited54, not new coverage counts.

These are same-authoring-session reviews. Continue automatically with the bounded
tests-only implementation and exact native/control evidence, then peer-review and
checkpoint before subsequent cases.
