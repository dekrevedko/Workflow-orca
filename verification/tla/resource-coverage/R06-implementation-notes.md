# R06 implementation candidate

Parent170dd69e; bounded repair approved in R06-astra-baseline-review.md. The exact
candidate manifest is ignored R06-development/implementation-freeze.json and
contains eight source files. No public API/schema or normative change.

Product changes:

- DurableLeaseGrantAuthority validates independent complete active W groups, or
  lazily resolves one original acquisition in the selected target's first W
  ordered native events. It checks lifecycle generation/instance, counts every
  same-holder acquisition before shape checks, validates request, unique IDs and
  ticket/event routing. Missing/ambiguous authority returns no group; read errors
  propagate. Trust remains the intact committed token/holder occurrence binding;
  arbitrary interior journal corruption or whole-obligation rebinding is outside
  the selected coherent provider contract.
- Recovery's Q closure no longer chooses nonempty lexical caches. Exact receipt
  validation uses the independent group and immutable identity/routing/deadline;
  ReviewMarked may change. Released ticket facts retain the validated full receipt
  including its review metadata. The live active-W reconciliation uses the same
  predicate and full retention. Legacy released-ID correction and ordinary no-ID
  release gaps keep their separate branches and existing status precedence.
- Discovery/no-receipt polling and settled replay do not read full histories.
  The existing native expected-W append and reread loop remain authoritative.

Test changes:

- Eight schedules per selected provider. A real routed Parallel child is used
  for WrongStableTicket's positive routing flank. Twelve named malformed variants
  are individually emitted and rejected: Y ID/generation/units/fiber/scope/owner/
  holder/pool/deadline, duplicate ID/member and missing Y. All keep real G truth.
- Missing/acquisition ambiguity/malformed competing evidence views preserve event
  positions and underlying native history. Full lexical cache and genuine receipt
  cannot replace missing authority. A controlled IOException must surface.
- Race captures same-base G proposals, actual provider G conflict/AlreadyConfirmed,
  the contender's materialized W batch before append, intervening native same-W
  sentinel, actual native W failure and a higher-W successful retry. Winner G
  response stays held through contender publication. Only winner ID is retained.
- Normal positive really marks X at1hour while Y's original deadline is2hours;
  diagnostics check every retained ticket fact. Exact promoted ID/units/generation,
  binding and W/G/history/payload replay stability and one physical rival execution
  are checked. Fixture review settings/nesting are optional and preserve R05 defaults.
- Existing six SQL controllers now retain raw phase markers, worker stdout/stderr,
  native exits/PIDs/kill facts and worker XML under ORCA_R06_PROCESS_OUTPUT before
  deleting their own temporary directories. Four winners are killed, two kept alive.

Development validation: initial complete24 rows passed on all three providers;
six existing SQL controllers passed with all six artifact directories retained;
Release -warnaserror build has0warnings/errors. A final24 rerun after strengthened
assertions is active. No final source/qualification credit yet: reviewed clean
checkpoint,15 models, source controls, affected regression and metadata/package/
Infrastructure/spec successors and final R08 hosted proof remain open.
