--------------------------- MODULE ShutdownContract ---------------------------
EXTENDS Naturals, FiniteSets
Observers == {1,2}
UnionIf(condition, owner) == IF condition THEN {owner} ELSE {}
Required(s) ==
  UnionIf(s.start # "new" /\ ~s.startReturned, "start")
  \cup UnionIf(s.unit \in {"active","terminal"}, "unit")
  \cup UnionIf(s.unit = "terminal", "handoff")
  \cup UnionIf(s.physical \in {"admitted","running"}, "physical")
  \cup UnionIf(s.callback = "entered", "callback")
  \cup UnionIf(s.dispatch = "owned", "dispatch")
  \cup UnionIf(s.worker = "working", "worker")
  \cup UnionIf(s.timer = "cleaning", "cleanup")
  \cup UnionIf(s.lostProof, "fault")
  \cup {IF o = 1 THEN "admission1" ELSE "admission2" : o \in {x \in Observers : s.observer[x] = "admitted"}}
  \cup UnionIf(s.observer[1] \in {"timerSetup","timerRegistered"}, "timerSetup")
  \cup {IF o = 1 THEN "report1" ELSE "report2" : o \in {x \in Observers : s.observer[x] = "reporting"}}
Demand(s) == Required(s) \cup UnionIf(s.dispatch = "needed", "required-dispatch")
OwnershipConserved(s) == Required(s) \subseteq s.owners
StableQuiescence(s) == s.phase = "Completed" =>
  /\ Demand(s) = {} /\ s.owners = {} /\ s.sealed /\ s.worker = "returned"
  /\ s.timer \in {"absent","disposed"} /\ ~s.lostProof
AdmissionSafety(s) ==
  /\ s.startAdmission \in {"none","Open"}
  /\ s.initAdmission \in {"none","Open"}
  /\ s.physicalAdmission \in {"none","Open","Closed"}
  /\ s.callbackAdmission \in {"none","Open","Closed"}
  /\ (s.stopEver => s.phase \in {"Stopping","Completed"})
AcceptanceAuthority(s) ==
  /\ ~(s.accepted /\ s.aborted)
  /\ (s.accepted => s.acceptPhase \in {"Open","Closed"})
  /\ (s.aborted => s.start # "refused")
Expected(raw) == IF raw.fault THEN "Faulted" ELSE IF raw.done THEN "Completed"
                 ELSE IF raw.cancel THEN "Cancelled" ELSE IF raw.deadline THEN "Deadline" ELSE "none"
ObserverDecisions(s) ==
  /\ (s.stopEver => s.phase \in {"Stopping","Completed"})
  /\ s.cancel = s.cancelInput /\ s.elapsed = s.deadlineInput
  /\ \A o \in Observers : s.result[o] # "none" =>
       /\ s.result[o] = Expected(s.raw[o])
       /\ (s.result[o] # "Completed" => s.hasPending[o])
StickyProof(s) ==
  /\ s.stopCount <= 1
  /\ (s.lostProof => s.fault /\ "fault" \in s.owners /\ s.phase # "Completed")
NeedsInternal(s) ==
  \/ (\E o \in Observers : s.observer[o] \in {"admitted","setup","timerSetup","timerRegistered","reporting","finally"})
  \/ (\E o \in Observers : s.observer[o] = "watching" /\
        (s.fault \/ s.phase = "Completed" \/ s.cancel[o] \/ s.elapsed[o]))
  \/ (s.unit = "terminal" /\ s.dispatch \in {"needed","owned","returned"})
  \/ (s.start = "initialized" /\ s.phase = "Stopping" /\ s.unit = "released")
  \/ (s.start \in {"accepted","aborted","refused"} /\ ~s.startReturned)
=============================================================================
