------------------------- MODULE EphemeralStructuredJoin -------------------------
EXTENDS Naturals, Integers, Sequences, FiniteSets
CONSTANTS Shape, Policy, N, Limit, Mutation
VARIABLE s
Ids == 1..N
C == INSTANCE StructuredJoinContract
Min(a,b) == IF a < b THEN a ELSE b
Active(t) == C!Active(t, Ids)
RECURSIVE Collect(_, _)
Collect(t, todo) == IF todo = {} THEN <<>> ELSE
  LET first == CHOOSE i \in todo : \A j \in todo : i <= j
  IN <<[id |-> first, kind |-> t.child[first]]>> \o Collect(t, todo \ {first})
AdmittedCount(t) == IF Mutation = "ReleaseOnPark"
  THEN Cardinality({i \in Ids : t.child[i] = "Runnable"})
  ELSE Cardinality(Active(t))
Refill(t) ==
  LET stop == IF Shape = "Parallel" THEN N
              ELSE Min(N, t.next + Limit - AdmittedCount(t))
      added == (t.next+1)..stop
  IN [t EXCEPT !.next = stop,
               !.child = [i \in Ids |-> IF i \in added THEN "Runnable" ELSE t.child[i]]]
Decide(t) ==
  IF Mutation = "SkipMerge" /\ C!Done(t, Ids) = Ids THEN t
  ELSE IF C!Done(t, Ids) = Ids \/ (Mutation = "EarlyFailure" /\ C!Failed(t, Ids) # {})
  THEN IF Policy = "All" /\ C!Failed(t, Ids) # {} /\ Mutation # "RecoverAllFailure"
       THEN [t EXCEPT !.phase = "Failed", !.paths = {},
              !.data = Collect(t, {i \in Ids : t.child[i] = "Failed"})]
       ELSE [t EXCEPT !.phase = "Completed", !.paths = {}, !.merges = @+1,
               !.resumes = @+1, !.data = IF Mutation = "CompletionOrder"
                 THEN [k \in 1..Len(t.order) |-> [id |-> t.order[k], kind |-> t.child[t.order[k]]]]
                 ELSE Collect(t, Ids)]
  ELSE t
Init == s = [phase |-> "Boot", child |-> [i \in Ids |-> "Pending"], next |-> 0,
             paths |-> {}, order |-> <<>>, data |-> <<>>, merges |-> 0, resumes |-> 0,
             ancestor |-> FALSE, replaced |-> FALSE, failedWithParked |-> FALSE,
             callbackFault |-> FALSE, commandAfterComplete |-> FALSE]
Start == s.phase = "Boot" /\ s' = Decide(Refill([s EXCEPT !.phase = "Active"]))
Select(i) == /\ s.phase = "Active" /\ s.child[i] = "Runnable"
             /\ i \notin s.paths /\ Cardinality(s.paths) < Limit
             /\ s' = [s EXCEPT !.paths = @ \cup {i}]
Park(i) == /\ s.phase = "Active" /\ i \in s.paths
           /\ s' = [s EXCEPT !.child[i] = "Parked", !.paths = @ \ {i}]
Wake(i) == /\ s.phase = "Active" /\ s.child[i] = "Parked"
           /\ s' = [s EXCEPT !.child[i] = "Runnable"]
Finish(i, result) ==
  /\ s.phase = "Active" /\ i \in s.paths
  /\ LET t == [s EXCEPT !.child[i] = result, !.paths = @ \ {i},
                        !.order = Append(@, i),
                        !.failedWithParked = @ \/ (result = "Failed" /\
                            \E j \in Ids \ {i} : s.child[j] = "Parked")]
         filled == Refill(t)
     IN s' = Decide([filled EXCEPT !.replaced = @ \/ filled.next > s.next])
Reconcile == /\ s.phase = "Active" /\ Refill(s).next > s.next
             /\ s' = Refill(s)
Fence == /\ s.phase = "Active"
         /\ s' = [s EXCEPT !.phase = "Terminal", !.ancestor = TRUE, !.paths = {},
                 !.child = [i \in Ids |-> IF s.child[i] \in {"Runnable","Parked","Pending"}
                                          THEN "Fenced" ELSE s.child[i]]]
PrecommitProjectorFailure == /\ s.phase = "Active" /\ s.paths # {}
                   /\ s' = [s EXCEPT !.phase = "CallbackFailed", !.callbackFault = TRUE,
                        !.paths = {}, !.child = [i \in Ids |->
                         IF s.child[i] \in {"Runnable","Parked","Pending"} THEN "Fenced" ELSE s.child[i]]]
RepeatMerge == /\ Mutation = "RepeatMerge" /\ s.phase = "Completed" /\ s.merges = 1
               /\ s' = [s EXCEPT !.merges = @+1, !.resumes = @+1]
LateCommand == /\ s.phase = "Completed" /\ ~s.commandAfterComplete
               /\ s' = [s EXCEPT !.commandAfterComplete = TRUE]
Internal == Start \/ Reconcile \/ RepeatMerge \/
  (\E i \in Ids : Select(i) \/ Park(i) \/ Finish(i,"Succeeded") \/ Finish(i,"Failed"))
Quiescent == ~ENABLED Internal /\ UNCHANGED s
Next == Internal \/ (\E i \in Ids : Wake(i)) \/ Fence \/ PrecommitProjectorFailure \/ LateCommand \/ Quiescent
Spec == Init /\ [][Next]_s
TypeAndReachability ==
  /\ s.phase \in {"Boot","Active","Completed","Failed","Terminal","CallbackFailed"}
  /\ s.child \in [Ids -> {"Pending","Runnable","Parked","Succeeded","Failed","Fenced"}]
  /\ s.next \in 0..N /\ s.order \in Seq(Ids) /\ Len(s.order) <= N
  /\ s.merges \in 0..2 /\ s.resumes \in 0..2
  /\ ((s.phase = "Boot" \/ (s.phase = "Active" /\
         (\E i \in Ids : s.child[i] = "Runnable"))) => ENABLED Internal)
SingleJoin == C!SingleJoin(s)
AllBeforeJoin == C!AllBeforeJoin(s, Ids)
OrderedResult == C!OrderedResult(s, N)
PolicyDecision == C!PolicyDecision(s, Ids, Policy)
TerminalFence == C!TerminalFence(s)
AdmissionBound == C!AdmissionBound(s, Ids, Shape, Limit)
PathOwnership == C!PathOwnership(s, Ids, Limit)
NoOrphans == C!NoOrphans(s, Ids)
NoReverseFailure == ~(s.phase = "Failed" /\ s.order = <<2,1>> /\ C!Failed(s,Ids) = Ids)
NoMixedOutcome == ~(s.phase = "Completed" /\ s.order = <<2,3,1>> /\
                    s.child[1] = "Failed" /\ s.child[2] = "Succeeded" /\ s.child[3] = "Failed")
NoFailureWithParked == ~s.failedWithParked
NoParkedPending == ~(s.phase = "Active" /\ s.next = 2 /\ N = 3 /\
                     s.child[1] = "Parked" /\ s.child[2] = "Parked")
NoReplacement == ~(s.replaced /\ s.child[1] = "Parked" /\ s.child[2] = "Failed" /\ s.next = 3)
NoCapOnePark == ~(s.phase = "Active" /\ Limit = 1 /\ s.next = 1 /\ s.child[1] = "Parked")
NoTerminalBeforeFinal == ~(s.ancestor /\ Len(s.order) = N-1)
NoCompleted == ~(s.phase = "Completed" /\ N > 0 /\ s.commandAfterComplete)
NoEmptyMerge == ~(N = 0 /\ s.merges = 1)
NoCallbackFailure == ~s.callbackFault
=============================================================================
