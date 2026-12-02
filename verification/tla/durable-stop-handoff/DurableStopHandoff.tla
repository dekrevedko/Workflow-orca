------------------------ MODULE DurableStopHandoff ------------------------
EXTENDS Naturals

CONSTANT Fault
Workers == {"A", "B"}
Held(w) == IF w = "A" THEN "heldA" ELSE "heldB"
VARIABLES stopped, inbox, signal, deliveredBy, matchAfterStop, claimRecord
vars == <<stopped, inbox, signal, deliveredBy, matchAfterStop, claimRecord>>

\* A already owns one prepared match. No claim or physical invocation is admitted yet.
Init == /\ stopped = FALSE /\ inbox = "received" /\ signal = "absent"
        /\ deliveredBy = "none" /\ matchAfterStop = FALSE
        /\ claimRecord = [worker |-> "none", stopped |-> FALSE]

Stop == /\ ~stopped /\ stopped' = TRUE
        /\ UNCHANGED <<inbox, signal, deliveredBy, matchAfterStop, claimRecord>>

FinishMatch == /\ inbox = "received"
               /\ inbox' = "applied" /\ signal' = "pending"
               /\ matchAfterStop' = stopped
               /\ UNCHANGED <<stopped, deliveredBy, claimRecord>>

Claim(w) == /\ signal = "pending"
            /\ (w = "B" \/ ~stopped \/ Fault = "AllowStoppedAClaim")
            /\ signal' = Held(w)
            /\ claimRecord' = [worker |-> w, stopped |-> stopped]
            /\ UNCHANGED <<stopped, inbox, deliveredBy, matchAfterStop>>

\* A claim admitted before Stop may settle afterward. This abstracts logical delivery,
\* not later provider mark acknowledgement, which is covered by continuation lease models.
Deliver(w) == /\ signal = Held(w)
              /\ signal' = "consumed" /\ deliveredBy' = w
              /\ UNCHANGED <<stopped, inbox, matchAfterStop, claimRecord>>

ReplacementService == Claim("B") \/ Deliver("B")
Next == Stop \/ FinishMatch \/ (\E w \in Workers : Claim(w) \/ Deliver(w))
Spec == Init /\ [][Next]_vars
FairSpec == Spec /\ WF_vars(ReplacementService)

NoPostStopClaim == ~(claimRecord.worker = "A" /\ claimRecord.stopped)
Conservation == /\ (inbox = "received" <=> signal = "absent")
                /\ (signal = "consumed" <=> deliveredBy # "none")
                /\ (inbox = "applied" => signal \in {"pending", "heldA", "heldB", "consumed"})
                /\ (signal = "consumed" => deliveredBy = claimRecord.worker)
OpenPendingAllowsLocalClaim == (~stopped /\ signal = "pending") => ENABLED Claim("A")
NoStoppedHandoffRecovery == ~(matchAfterStop /\ deliveredBy = "B")
RecoveredAfterStoppedMatch == (matchAfterStop /\ inbox = "applied") ~> (deliveredBy = "B")
=============================================================================
