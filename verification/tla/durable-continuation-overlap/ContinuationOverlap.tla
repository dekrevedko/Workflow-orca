------------------------ MODULE ContinuationOverlap ------------------------
EXTENDS Naturals
CONSTANT FenceAppend
Workers == {"A", "B"}
VARIABLES row, attempt, expired, phase, seen, commits, commonRead
vars == <<row, attempt, expired, phase, seen, commits, commonRead>>
Init == /\ row = "claimed" /\ attempt = 1 /\ expired = FALSE
        /\ phase = [w \in Workers |-> IF w = "A" THEN "read" ELSE "idle"]
        /\ seen = [w \in Workers |-> 0] /\ commits = 0 /\ commonRead = FALSE
Expire == /\ ~expired /\ expired' = TRUE
          /\ UNCHANGED <<row, attempt, phase, seen, commits, commonRead>>
Reclaim == /\ row = "claimed" /\ attempt = 1 /\ expired /\ phase["B"] = "idle"
           /\ row' = "claimed" /\ attempt' = 2 /\ phase' = [phase EXCEPT !["B"] = "read"]
           /\ UNCHANGED <<expired, seen, commits, commonRead>>
Read(w) == /\ phase[w] = "read"
           /\ phase' = [phase EXCEPT ![w] = IF commits = 0 THEN "append" ELSE "mark"]
           /\ seen' = [seen EXCEPT ![w] = commits]
           /\ commonRead' = (commonRead \/ (w = "B" /\ commits = 0 /\ phase["A"] = "append"))
           /\ UNCHANGED <<row, attempt, expired, commits>>
Append(w) == /\ phase[w] = "append"
             /\ commits' = IF ~FenceAppend \/ seen[w] = commits THEN commits + 1 ELSE commits
             /\ phase' = [phase EXCEPT ![w] = "mark"]
             /\ UNCHANGED <<row, attempt, expired, seen, commonRead>>
Mark(w) == /\ phase[w] = "mark"
           /\ row' = IF (IF w = "A" THEN 1 ELSE 2) = attempt /\ row = "claimed" THEN "dispatched" ELSE row
           /\ phase' = [phase EXCEPT ![w] = "done"]
           /\ UNCHANGED <<attempt, expired, seen, commits, commonRead>>
Done == row = "dispatched" /\ phase["A"] = "done" /\ phase["B"] \in {"idle", "done"}
Next == Expire \/ Reclaim \/ (\E w \in Workers : Read(w) \/ Append(w) \/ Mark(w))
        \/ (Done /\ UNCHANGED vars)
Spec == Init /\ [][Next]_vars
SingleCommit == commits <= 1
DispatchedHasCommit == row = "dispatched" => commits > 0
LiveReplacementClaim == attempt = 2 /\ phase["B"] # "done" => row = "claimed"
NoCommonRead == ~commonRead
=============================================================================
