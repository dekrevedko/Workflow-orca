---- MODULE AtomicDelivery ----
EXTENDS Naturals
CONSTANT Mode
VARIABLES applied, journal, checkpoint, outgoing, stage, crashed
vars == <<applied, journal, checkpoint, outgoing, stage, crashed>>
Init == /\ applied = FALSE /\ journal = 1 /\ checkpoint = 1
        /\ outgoing = 0 /\ stage = "ready" /\ crashed = FALSE
Begin == /\ stage = "ready" /\ stage' = "open"
         /\ UNCHANGED <<applied,journal,checkpoint,outgoing,crashed>>
Commit == /\ stage = "open" /\ ~applied
          /\ applied' = TRUE /\ journal' = journal + 1 /\ checkpoint' = journal + 1
          /\ outgoing' = IF Mode = "Omit" THEN 0 ELSE 1
          /\ stage' = "reply" /\ UNCHANGED crashed
Crash == /\ stage \in {"open","reply"} /\ ~crashed
         /\ crashed' = TRUE /\ stage' = "ready"
         /\ outgoing' = IF Mode = "Leak" /\ stage = "open" /\ ~applied THEN 1 ELSE outgoing
         /\ UNCHANGED <<applied,journal,checkpoint>>
Replay == /\ stage = "open" /\ applied
          /\ stage' = "reply" /\ outgoing' = IF Mode = "Repeat" THEN outgoing + 1 ELSE outgoing
          /\ UNCHANGED <<applied,journal,checkpoint,crashed>>
Ack == /\ stage = "reply" /\ stage' = "done"
       /\ UNCHANGED <<applied,journal,checkpoint,outgoing,crashed>>
Next == Begin \/ Commit \/ Crash \/ Replay \/ Ack \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
Fair == Spec /\ WF_vars(Begin) /\ WF_vars(Commit) /\ WF_vars(Replay) /\ WF_vars(Ack)
Atomic == /\ journal = checkpoint /\ journal = 1 + outgoing
          /\ outgoing = (IF applied THEN 1 ELSE 0)
Done == <>(stage = "done")
NoRetry == ~(crashed /\ applied /\ stage = "open")
====
