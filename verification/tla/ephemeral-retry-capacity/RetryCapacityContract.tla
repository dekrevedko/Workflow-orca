-------------------------- MODULE RetryCapacityContract --------------------------
EXTENDS Naturals, FiniteSets, Sequences

Victim == {1,2}
Eligible(kind) == kind \in {"failure","timeout"}
Successes(s) == {i \in s.applied : s.choice[i] = "success"}
ExpectedMarker(s) == IF Successes(s) = {} THEN 17
                     ELSE IF 2 \in Successes(s) THEN 22 ELSE 11
ExpectedStatus(s, budget) ==
  IF s.cancelled THEN "cancelled"
  ELSE IF (\E i \in Successes(s) : i \in s.methodDone) THEN "completed"
  ELSE IF (\E i \in s.applied \cap s.methodDone : s.choice[i] = "excluded" \/ i = budget) THEN "failed"
  ELSE "none"
CoordinatesAndBudget(s, budget) ==
  /\ s.spent = Cardinality({i \in s.applied : i < budget /\ Eligible(s.choice[i])})
  /\ \A i \in s.admitted :
       /\ i <= budget /\ s.context[i].operation = "victim-operation"
       /\ s.context[i].ordinal = i
       /\ (i = 2 => 1 \in s.applied /\ Eligible(s.choice[1]))
AuthorizedState(s, budget) ==
  /\ s.marker = ExpectedMarker(s)
  /\ s.status = ExpectedStatus(s, budget)
  /\ \A i \in s.admitted : s.context[i].input = 17
CapacityProtection(s, capacity) ==
  /\ s.active = Cardinality(s.held)
  /\ (capacity = 1 => s.active <= 1)
  /\ (capacity = 0 => s.granted = {} /\ s.held = {})
  /\ \A i \in s.admitted : capacity = 1 /\ i \notin s.wrapped => i \in s.held
  /\ (s.rivalEntered /\ ~s.rivalWrapped => 3 \in s.held)
ExactRelease(s) ==
  /\ \A i \in {1,2,3} : s.releases[i] <= 1
  /\ s.held = s.granted \ {i \in {1,2,3} : s.releases[i] > 0}
OwnedWork(s) == (s.admitted \ s.wrapped) \cup s.callbacks \cup s.releaseWork
SettlementSound(s) == s.receipt =>
  /\ s.status # "none" /\ s.lane = 0 /\ OwnedWork(s) = {}
  /\ ~s.retryWork /\ s.resourceWork = {}
QueuedCancellation(s) == s.cancelled => 2 \notin s.admitted /\ s.status = "cancelled"
NeedsInternal(s, capacity) ==
  \/ s.lane \in s.applied
  \/ (\E i \in s.admitted :
        s.decision[i] = "timeout" /\ i \notin s.handoff)
  \/ (\E i \in s.admitted :
        /\ i \notin s.applied /\ s.decision[i] # "none"
        /\ (IF s.decision[i] = "timeout"
              THEN i \in s.handoff /\ (i \notin s.syncTransfer \/ i \notin s.held)
              ELSE i \in s.wrapped))
  \/ (capacity = 1 /\ \E i \in s.transferred : i \in s.wrapped /\ i \in s.held)
  \/ (s.status # "none" /\ s.lane = 0 /\ OwnedWork(s) = {} /\ ~s.retryWork /\ s.resourceWork = {} /\ ~s.receipt)
=============================================================================
