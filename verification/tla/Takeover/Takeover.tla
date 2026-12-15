---- MODULE Takeover ----
EXTENDS Naturals
CONSTANT Mode
VARIABLES generation, active, expired, terminal, stale, dead
vars == <<generation, active, expired, terminal, stale, dead>>
Init == /\ generation = 1 /\ active = TRUE /\ expired = FALSE /\ terminal = 0 /\ stale = FALSE /\ dead = FALSE
Lose == /\ generation = 1 /\ ~dead /\ terminal = 0
        /\ dead' = TRUE /\ UNCHANGED <<generation, active, expired, terminal, stale>>
Expire == /\ active /\ ~expired /\ terminal = 0 /\ generation < 3
          /\ expired' = TRUE /\ UNCHANGED <<generation, active, terminal, stale, dead>>
Claim == /\ generation < 3 /\ terminal = 0
         /\ (~active \/ expired \/ Mode = "Early")
         /\ stale' = (stale \/ (active /\ ~expired))
         /\ generation' = generation + 1 /\ active' = TRUE /\ expired' = FALSE
         /\ UNCHANGED <<terminal, dead>>
Retry == /\ active /\ generation = 2 /\ terminal = 0
         /\ active' = FALSE /\ UNCHANGED <<generation, expired, terminal, stale, dead>>
Finish(i) == /\ i <= generation /\ terminal = 0 /\ active
             /\ (i = generation \/ Mode = "Stale")
             /\ (i # 1 \/ ~dead)
             /\ terminal' = i /\ active' = FALSE
             /\ UNCHANGED <<generation, expired, stale, dead>>
Next == Lose \/ Expire \/ Claim \/ Retry \/ (\E i \in 1..3 : Finish(i)) \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
Fair == Spec /\ WF_vars(Expire) /\ WF_vars(Claim) /\ WF_vars(Finish(generation))
Fenced == terminal = 0 \/ terminal = generation
NoEarly == ~stale
NoTakeover == ~(dead /\ terminal = 3)
Settled == <>(terminal # 0)
====
