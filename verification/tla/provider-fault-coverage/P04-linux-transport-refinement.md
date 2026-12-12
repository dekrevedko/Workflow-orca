# P04 — bind observed Linux failures to their actual operations

Prospective refinement, 10 December 2026. Master `3e86f3ea` and the parallel
transport fix `781e98eb` are integrated at `9687df8d`. Astra 6.2 inspected the
actual P04 primary and source-control artifacts from hosted run `47888334252`:
two native positives and all four named stale-attempt failures have passing
flanks. The 99 green checks qualify that historical source. This refinement
requires fresh native evidence and final-source hosted qualification.

The PostgreSQL writer can report a top-level `PostgresException`, SQLSTATE
`57P01`, severity `FATAL`, and MessageText exactly
`terminating connection due to unexpected postmaster exit`. Only the staged
writer accepts this response. Require independently measured InvariantSeverity
`FATAL`, a null inner exception, an exact native header and matching exception
data. Reject a raw nested-exception marker even when a structured record claims
null. Other server exceptions fail without a transport fallback. Ordinary
IO/socket failures retain the existing non-timeout, non-cancellation rule. The
fresh outage login remains an ordinary transport probe.

All five SQL Server passing pairs had one error, coordinates `0/20/0`, no inner
exception and no `Error Number` trailer. Its exact message depends on the role:

- Fresh outage login: `A connection was successfully established with the server, but then an error occurred during the pre-login handshake. (provider: TCP Provider, error: 0 - Success)`
- Staged writer: `A transport-level error has occurred when receiving results from the server. (provider: TCP Provider, error: 2 - Connection was terminated)`

Bind the native exception and artifact checker to the exact role-specific
message, one error, measured null inner, exact first SqlException header and
absence of an exception chain or error-number trailer. Retain the existing
nonzero transport codes. This does not establish a generic policy for error zero.

Coherent artifact controls challenge swapped roles, a correct TCP suffix under
an unrelated message, class/state/count/type, raw and structured inner failures,
timeouts, missing measurements and decorated zero. PostgreSQL controls challenge
SQLSTATE, both severities, administrator-shutdown text, exception class, raw
severity and both representations of a nested exception. Each must fail at its
named guard with a restored positive. Altered artifacts are checker evidence;
actual Linux server/zero branches need fresh hosted native observations.

Owned container identity, real staged native transactions, SIGKILL/exit137,
retained volume and marker, stable forwarding route, changed boot, complete
native pre-initialization frames and live stale-attempt fencing remain required.
No runtime behavior, public API, storage format or protocol is changed.

The design review and reproducible original checker counterexamples are under
`.codex-run/provider-fault/resume-2026-12-10/p04-review/`; they are same-authoring-
session Astra technical reviews. Resulting implementation and executed evidence
have separate review gates.
