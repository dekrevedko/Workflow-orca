---- MODULE LeaseRepair ----
EXTENDS Naturals, FiniteSets
CONSTANT Mode
Owners == {1, 2}
Ids == {1, 2}
VARIABLES receipt, tomb, promoted, version, scan, crashed, stale
vars == <<receipt, tomb, promoted, version, scan, crashed, stale>>
Empty == [o \in Owners |-> 0]
Init == /\ receipt = Empty /\ tomb = Empty /\ promoted = Empty
        /\ version = [o \in Owners |-> 1] /\ scan = Empty
        /\ crashed = FALSE /\ stale = FALSE

\* A successful governance transaction binds the confirmation ID and transfers
\* its single unit to the waiting successor. Each owner has a separate pool.
Confirm(o, id) ==
    /\ (receipt[o] = 0 \/ (Mode = "DoubleRelease" /\ promoted[o] < 2))
    /\ (Mode = "Reuse" \/ \A other \in Owners : receipt[other] # id)
    /\ receipt' = [receipt EXCEPT ![o] = id]
    /\ promoted' = [promoted EXCEPT ![o] = @ + 1]
    /\ UNCHANGED <<tomb, version, scan, crashed, stale>>

\* Discovery reads pages independently. A second publisher can advance the
\* workflow while the first reconciler is still scanning another page.
Read(o) ==
    /\ scan[o] # version[o]
    /\ scan' = [scan EXCEPT ![o] = version[o]]
    /\ UNCHANGED <<receipt, tomb, promoted, version, crashed, stale>>
Advance(o) ==
    /\ tomb[o] = 0 /\ version[o] = 1
    /\ version' = [version EXCEPT ![o] = 2]
    /\ UNCHANGED <<receipt, tomb, promoted, scan, crashed, stale>>

Publish(o, source) ==
    /\ tomb[o] = 0 /\ receipt[source] # 0 /\ scan[o] # 0
    /\ (Mode = "Foreign" \/ source = o)
    /\ (Mode = "NoFence" \/ scan[o] = version[o])
    /\ tomb' = [tomb EXCEPT ![o] = receipt[source]]
    /\ stale' = (stale \/ scan[o] # version[o])
    /\ version' = [version EXCEPT ![o] = @ + 1]
    /\ UNCHANGED <<receipt, promoted, scan, crashed>>
Crash ==
    /\ ~crashed /\ \E o \in Owners : receipt[o] # 0 /\ tomb[o] = 0
    /\ crashed' = TRUE /\ scan' = Empty
    /\ UNCHANGED <<receipt, tomb, promoted, version, stale>>
Next == (\E o \in Owners : Read(o) \/ Advance(o) \/
           (\E id \in Ids : Confirm(o, id)) \/ (\E source \in Owners : Publish(o, source)))
        \/ Crash \/ UNCHANGED vars
Spec == Init /\ [][Next]_vars
Fair == Spec /\ \A o \in Owners : WF_vars(Read(o)) /\ WF_vars(Publish(o,o))
Capacity == \A o \in Owners : promoted[o] + (IF receipt[o] = 0 THEN 1 ELSE 0) = 1
Binding == receipt[1] = 0 \/ receipt[1] # receipt[2]
Agreement == \A o \in Owners : tomb[o] = 0 \/ tomb[o] = receipt[o]
Fresh == ~stale
Repair == \A o \in Owners : (receipt[o] # 0) ~> (tomb[o] # 0)
NoCrashRepair == ~(crashed /\ tomb[1] # 0 /\ tomb[2] # 0)
====
