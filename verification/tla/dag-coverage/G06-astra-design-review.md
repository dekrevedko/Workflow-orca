# G06 prospective design review

Astra 6.2 provider peer approved design SHA-256
`ea73c4f8deb6cb7a8da3944e38da33feda00dc79225d2a2b784deb73d251ee36`
on 2026-12-05, following the separate inventory peer's public-API feasibility
audit. Same-authoring-session technical review; no execution credit yet.

Implementation must bind each run's distinct child/wait/correlation and workflow
definition, confirm both are still parked before operating, and route the one
success event using saved/live matching coordinates. Check exact independent
input fingerprints and both definition triples on divergent input. Cancellation
must include terminal child status plus precise typed unavailable outputs and no
dependent child. Compare sequenced snapshots structurally, including timestamps,
rather than relying on record equality over IReadOnlyList fields.

Distinguish all resolved package assets from actually participating loaded
assemblies. Bind actual location/SHA/MVID and independently observed PID/exit,
journey nonce and previous receipt's actual bytes. An audit-only metadata load
does not establish provider participation. Use bounded cleanup/join in finally.
If the cold read starts hosting pumps, claim no explicit redelivery, not storage
nonmutation. Compare actual provenance candidates; do not assume which package
changed. Installed-public graceful recovery remains separate from inherited
project-reference forced-kill controllers and from release/publication.
