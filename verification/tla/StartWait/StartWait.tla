---- MODULE StartWait ----
EXTENDS Naturals
CONSTANT Mode
Drivers == {1, 2, 3}
Owner(d) == IF d = 3 THEN 2 ELSE 1
VARIABLES active, read, finished, rejected, count
vars == <<active, read, finished, rejected, count>>
Init == /\ active = 0 /\ read = {} /\ finished = {} /\ rejected = {} /\ count = 0
Load(d) == /\ d \notin read /\ d \notin finished /\ active = 0
           /\ read' = read \cup {d} /\ UNCHANGED <<active, finished, rejected, count>>
Cancel(d) == /\ d \in read /\ d \notin finished
             /\ finished' = finished \cup {d} /\ UNCHANGED <<active, read, rejected, count>>
Commit(d) == /\ d \in read /\ d \notin finished
             /\ LET fresh == active = 0 \/ Mode = "NoFence"
                    ambiguous == ~fresh /\ (active # Owner(d) \/ Mode = "RejectReplay")
                IN /\ active' = IF fresh THEN Owner(d) ELSE active
                   /\ count' = IF fresh THEN count + 1 ELSE count
                   /\ rejected' = IF ambiguous THEN rejected \cup {d} ELSE rejected
             /\ finished' = finished \cup {d} /\ UNCHANGED read
Next == (\E d \in Drivers : Load(d) \/ Cancel(d) \/ Commit(d)) \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
Unique == count <= 1
Replay == \A d \in rejected : Owner(d) # active
====
