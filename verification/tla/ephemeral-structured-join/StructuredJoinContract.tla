------------------------- MODULE StructuredJoinContract -------------------------
EXTENDS Naturals, Sequences, FiniteSets
Active(t, ids) == {i \in ids : t.child[i] \in {"Runnable", "Parked"}}
Done(t, ids) == {i \in ids : t.child[i] \in {"Succeeded", "Failed"}}
Failed(t, ids) == {i \in ids : t.child[i] = "Failed"}
IdentityOrder(n) == [k \in 1..n |-> k]
FailureOrder(t, n) == SelectSeq(IdentityOrder(n), LAMBDA i : t.child[i] = "Failed")
SingleJoin(t) == t.merges <= 1 /\ t.resumes = t.merges
AllBeforeJoin(t, ids) ==
  t.phase \in {"Completed", "Failed"} => Done(t, ids) = ids
OrderedResult(t, n) ==
  /\ (t.merges > 0 => t.data = [k \in 1..n |-> [id |-> k, kind |-> t.child[k]]])
  /\ (t.phase = "Failed" =>
       LET failures == FailureOrder(t,n)
       IN t.data = [k \in 1..Len(failures) |-> [id |-> failures[k], kind |-> "Failed"]])
PolicyDecision(t, ids, policy) ==
  /\ (t.phase = "Active" => Done(t, ids) # ids)
  /\ (t.phase = "Completed" => t.merges = 1 /\ t.resumes = 1 /\
       (policy = "Outcomes" \/ Failed(t, ids) = {}))
  /\ (t.phase = "Failed" => policy = "All" /\ Failed(t, ids) # {} /\
       t.merges = 0 /\ t.resumes = 0)
TerminalFence(t) == t.ancestor => t.merges = 0 /\ t.resumes = 0
AdmissionBound(t, ids, shape, limit) ==
  shape = "ForEach" => Cardinality(Active(t, ids)) <= limit
PathOwnership(t, ids, limit) ==
  /\ t.paths \subseteq {i \in ids : t.child[i] = "Runnable"}
  /\ Cardinality(t.paths) <= limit
NoOrphans(t, ids) == t.phase # "Active" /\ t.phase # "Boot" =>
  Active(t, ids) = {} /\ t.paths = {}
=============================================================================
