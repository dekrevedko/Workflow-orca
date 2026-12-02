# R04 G1 and G2 design review

Verdict: all three commissioned Astra6.2 formal, inventory and provider peers
APPROVE G1 persistence/ownership and G2 deadline/body design at exact SHA-256
0482da161e222e6fbcc754f12f94e3fcd7a20522bac52a6c849b94b7509ef13f for
R04-wake-continuation-design.md. Entry is c9c83e9bb09029d4a6912a4b2d07dd70057537b0;
fetched integrated master remains bc6f142b4381cf132b8584749f39727a52dd6805.
These are same-authoring-session technical reviews, not outside-session, owner,
merge or release acceptance. No R04 execution evidence exists at this gate.

Approved inventory: four new native schedules on each selected provider (twelve
rows), sixteen compiled explicit SQL Hosted flanks and ten unchanged GrantWake
profiles. The apparent durable DR-AC-022 grant-restart test is compile-excluded
and receives no credit. No new formal model or reproduced product defect is
established by the inventory. Existing models retain their actual bounds and
fair-service assumptions, rather than proving the new native compositions.

Review corrections incorporated: E2's original public acceptor is quiescent after
real durable acceptance, so Duplicate(E1) must cause the observed E2 match. The
consume record's own journal EventId is distinct from original inbound identity;
bind that identity through exact pending state, match and command order. Each
decisive cold-pump schedule isolates the exact match-generated Continue with its
native claim/dispatch attempt and mark; prior native signal clearing is labelled
fixture preparation. Missing-Continue faults suppress actual matched-decision
output, since removing IsUnblockingEvent alone may survive a Running status.

Deadline rejection preserves the prepared inbox and W preconditions and asserts
each provider's actual owning conflict. InMemory/SQL Server can reject Poisoned
inbox state before W; PostgreSQL checks route then W and may report the version
conflict first. Independently inspect terminal W and accepted Direct-event poison,
then the separate G release receipt and compensated W. Already Applied events
retain their state. No resource-acquisition timeout, token-bearing public ingress,
global exactly-once body, database restart or B process-death claim is inferred.

Exact implementation/source pins, meaningful five source controls, actual clean
native/model/provider qualification and later evidence review remain separate gates.
