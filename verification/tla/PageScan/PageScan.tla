---- MODULE PageScan ----
EXTENDS Naturals, TLC
CONSTANT Fence
Owners == {1, 2}
VARIABLES rev, cached, released, bad
vars == <<rev, cached, released, bad>>
Init == /\ rev = [i \in Owners |-> 1]
        /\ cached = [i \in Owners |-> 0]
        /\ released = {}
        /\ bad = FALSE
Read(i) == /\ cached[i] # rev[i]
           /\ cached' = [cached EXCEPT ![i] = rev[i]]
           /\ UNCHANGED <<rev, released, bad>>
Replace(i) == /\ rev[i] = 1 /\ i \notin released
              /\ rev' = [rev EXCEPT ![i] = 2]
              /\ UNCHANGED <<cached, released, bad>>
Publish(i) == /\ i \notin released /\ cached[i] > 0
              /\ (~Fence \/ cached[i] = rev[i])
              /\ released' = released \cup {i}
              /\ bad' = (bad \/ cached[i] # rev[i])
              /\ UNCHANGED <<rev, cached>>
Next == (\E i \in Owners : Read(i) \/ Replace(i) \/ Publish(i)) \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
FreshRelease == ~bad
Mixed == ~(cached[1] = 1 /\ rev[1] = 2 /\ cached[2] = 2)
====
