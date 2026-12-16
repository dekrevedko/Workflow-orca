---- MODULE PolicyJoin ----
EXTENDS Naturals
CONSTANT Mode
VARIABLES tries, first, sibling, outcome, late, cancelledAt
vars == <<tries, first, sibling, outcome, late, cancelledAt>>
Init == /\ tries = 1 /\ first = "running" /\ sibling = FALSE
        /\ outcome = "open" /\ late = FALSE /\ cancelledAt = 0
Expire == /\ outcome = "open" /\ first = "running"
          /\ first' = IF tries = 1 THEN "retry" ELSE "failed"
          /\ late' = TRUE /\ UNCHANGED <<tries, sibling, outcome, cancelledAt>>
Retry == /\ first = "retry" /\ (outcome = "open" \/ Mode = "IgnoreCancel")
         /\ tries' = 2 /\ first' = "running" /\ UNCHANGED <<sibling, outcome, late, cancelledAt>>
LateReturn == /\ late /\ late' = FALSE
              /\ first' = IF Mode = "Late" THEN "stale" ELSE first
              /\ UNCHANGED <<tries, sibling, outcome, cancelledAt>>
Success == /\ outcome = "open" /\ first = "running" /\ first' = "accepted"
           /\ UNCHANGED <<tries, sibling, outcome, late, cancelledAt>>
Sibling == /\ outcome = "open" /\ ~sibling /\ sibling' = TRUE
           /\ UNCHANGED <<tries, first, outcome, late, cancelledAt>>
Cancel == /\ outcome = "open" /\ outcome' = "cancelled" /\ cancelledAt' = tries
          /\ UNCHANGED <<tries, first, sibling, late>>
Join == /\ outcome = "open" /\ first = "accepted" /\ (sibling \/ Mode = "Partial")
        /\ outcome' = "joined" /\ UNCHANGED <<first, tries, sibling, late, cancelledAt>>
Fail == /\ outcome = "open" /\ first = "failed" /\ outcome' = "failed"
        /\ UNCHANGED <<first, tries, sibling, late, cancelledAt>>
Next == Expire \/ Retry \/ Success \/ Sibling \/ Cancel \/ Join \/ Fail \/ LateReturn \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
Fair == Spec /\ WF_vars(Retry) /\ WF_vars(Success) /\ WF_vars(Sibling) /\ WF_vars(Join) /\ WF_vars(Fail)
Complete == outcome # "joined" \/ (first = "accepted" /\ sibling)
NoRestart == cancelledAt = 0 \/ tries = cancelledAt
NoStale == first # "stale"
NoRetryJoin == ~(tries = 2 /\ outcome = "joined")
Progress == <>(outcome # "open")
====
