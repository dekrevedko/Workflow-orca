--------------------------- MODULE EphemeralShutdown ---------------------------
EXTENDS Naturals, FiniteSets
CONSTANTS FaultMode, Mutation, Work
ASSUME FaultMode \in BOOLEAN /\ Work \in {"Start","Physical","Callback"}
VARIABLE s
vars == <<s>>
C == INSTANCE ShutdownContract
Observers == {1,2}
Phases == {"Open","Closed","Stopping","Completed"}
OwnerDomain == {"start","unit","handoff","physical","callback","dispatch","worker","cleanup","fault",
                "admission1","admission2","timerSetup","report1","report2"}
AdmissionOwner(o) == IF o = 1 THEN "admission1" ELSE "admission2"
ReportOwner(o) == IF o = 1 THEN "report1" ELSE "report2"
Init == s = [phase |-> "Open", owners |-> {}, start |-> "new", startReturned |-> FALSE,
  startAdmission |-> "none", initAdmission |-> "none", unit |-> "absent",
  accepted |-> FALSE, aborted |-> FALSE, acceptPhase |-> "none", physical |-> "new",
  physicalAdmission |-> "none", enteredAfterStop |-> FALSE,
  callback |-> "new", callbackAdmission |-> "none", rejectedCallback |-> FALSE,
  dispatch |-> "none", worker |-> "none", sealed |-> FALSE,
  timer |-> "absent", timerPath |-> "none", timerTakes |-> 0,
  observer |-> [o \in Observers |-> "new"], begun |-> {}, cancel |-> [o \in Observers |-> FALSE],
  elapsed |-> [o \in Observers |-> FALSE], result |-> [o \in Observers |-> "none"],
  raw |-> [o \in Observers |-> [fault |-> FALSE, done |-> FALSE, cancel |-> FALSE, deadline |-> FALSE]],
  hasPending |-> [o \in Observers |-> FALSE], stopEver |-> FALSE, stopCount |-> 0, stopOrigin |-> "none",
  cancelInput |-> [o \in Observers |-> FALSE], deadlineInput |-> [o \in Observers |-> FALSE],
  interruptedBeforeDone |-> [o \in Observers |-> FALSE], reportWonZero |-> FALSE,
  fault |-> FALSE, lostProof |-> FALSE, stopAbandoned |-> FALSE,
  closedAcceptance |-> FALSE, preInstance |-> FALSE, successorLast |-> FALSE,
  callbackAfterSeal |-> FALSE, completedOverInterrupt |-> FALSE]

\* One gate section: debit, zero check, timer Take and cleanup Own (or done).
Drop(st, owners) ==
  LET left == st.owners \ owners
      next == [st EXCEPT !.owners = left]
  IN IF st.phase = "Stopping" /\ left = {} /\ ~st.fault
     THEN IF st.timer = "armed"
          THEN [next EXCEPT !.owners = {"cleanup"}, !.timer = "cleaning", !.timerPath = "zero",
                  !.timerTakes = @ + 1,
                  !.phase = IF Mutation = "PrematureTimerDone" THEN "Completed" ELSE @]
          ELSE [next EXCEPT !.phase = "Completed"]
     ELSE next
Close == /\ s.phase = "Open" /\ s' = [s EXCEPT !.phase = "Closed"]
AdmitStart ==
  /\ s.phase = "Open" /\ s.start = "new" /\ Work # "Callback"
  /\ s' = [s EXCEPT !.start = "admitted", !.owners = @ \cup {"start"}, !.startAdmission = s.phase]
EnterInit ==
  /\ s.start = "admitted" /\ s.phase = "Open"
  /\ s' = [s EXCEPT !.start = "init", !.initAdmission = s.phase]
RefuseInit ==
  /\ s.start = "admitted" /\ s.phase # "Open"
  /\ s' = [s EXCEPT !.start = "refused"]
ReturnInit ==
  /\ s.start = "init"
  /\ s' = [s EXCEPT !.start = "initialized", !.unit = "active", !.owners = @ \cup {"unit"}]
Accept ==
  /\ s.start = "initialized"
  /\ (s.phase \in {"Open","Closed"} \/ Mutation = "AcceptAfterStop")
  /\ s' = [s EXCEPT !.start = "accepted", !.accepted = TRUE, !.acceptPhase = s.phase,
                    !.closedAcceptance = s.phase = "Closed"]
Abort ==
  /\ s.start = "initialized" /\ s.phase = "Stopping" /\ s.unit = "released"
  /\ s' = [s EXCEPT !.start = "aborted", !.aborted = TRUE]
ReturnStart ==
  /\ s.start \in {"accepted","aborted","refused"} /\ ~s.startReturned
  /\ s' = Drop([s EXCEPT !.startReturned = TRUE], {"start"})
AdmitPhysical ==
  /\ Work = "Physical" /\ s.unit = "active" /\ s.physical = "new" /\ s.phase \in {"Open","Closed"}
  /\ s' = [s EXCEPT !.physical = "admitted", !.physicalAdmission = s.phase, !.owners = @ \cup {"physical"}]
EnterBody ==
  /\ s.physical = "admitted"
  /\ s' = [s EXCEPT !.physical = "running", !.enteredAfterStop = s.phase = "Stopping"]
ReturnBody ==
  /\ s.physical = "running"
  /\ s' = Drop([s EXCEPT !.physical = "returned"], {"physical"})
EnterCallback ==
  /\ Work = "Callback" /\ s.callback = "new"
  /\ (s.phase \in {"Open","Closed"} \/ (Mutation = "CallbackAfterStop" /\ s.phase = "Stopping"))
  /\ s' = [s EXCEPT !.callback = "entered", !.callbackAdmission = s.phase,
      !.owners = IF Mutation = "IgnoreCallback" THEN @ ELSE @ \cup {"callback"}]
RejectCallback ==
  /\ s.callback = "new" /\ s.phase \in {"Stopping","Completed"} /\ ~s.rejectedCallback
  /\ s' = [s EXCEPT !.rejectedCallback = TRUE]
ReturnCallback ==
  /\ s.callback = "entered"
  /\ s' = Drop([s EXCEPT !.callback = "returned"], {"callback"})
\* SignalTerminal atomically publishes terminal and owns handoff under active owner.
PublishTerminal ==
  /\ s.unit = "active" /\ (s.phase = "Stopping" \/ s.physical = "returned" \/ Work = "Start")
  /\ s' = [s EXCEPT !.unit = "terminal", !.dispatch = "needed", !.owners = @ \cup {"handoff"}]
AcquireDispatch ==
  /\ s.unit = "terminal" /\ s.dispatch = "needed"
  /\ s' = [s EXCEPT !.dispatch = "owned", !.owners = @ \cup {"dispatch"}]
ReleasePredecessor ==
  /\ s.unit = "terminal" /\ s.dispatch \in {"owned","returned"}
  /\ s' = Drop([s EXCEPT !.unit = "released"], {"unit","handoff"})
ReturnDispatch ==
  /\ s.dispatch = "owned"
  /\ s' = Drop([s EXCEPT !.dispatch = "returned"], {"dispatch"})
EarlyPredecessor ==
  /\ Mutation = "GapHandoff" /\ s.unit = "terminal" /\ s.dispatch = "needed"
  /\ s' = Drop([s EXCEPT !.unit = "released"], {"unit","handoff"})

AdmitObserver(o) ==
  /\ s.observer[o] = "new"
  /\ s' = IF s.phase = "Completed"
          THEN [s EXCEPT !.observer[o] = "returned", !.result[o] = "Completed",
            !.raw[o] = [fault |-> s.lostProof, done |-> TRUE, cancel |-> s.cancelInput[o], deadline |-> s.deadlineInput[o]]]
          ELSE [s EXCEPT !.observer[o] = "admitted", !.owners = @ \cup {AdmissionOwner(o)}]
BeginStop(o) ==
  /\ s.observer[o] = "admitted" /\ o \notin s.begun
  /\ s' = IF s.phase \in {"Open","Closed"}
          THEN [s EXCEPT !.phase = "Stopping", !.worker = "working", !.owners = @ \cup {"worker"},
                        !.begun = @ \cup {o}, !.stopCount = @ + 1, !.stopEver = TRUE, !.stopOrigin = s.phase]
          ELSE [s EXCEPT !.begun = @ \cup {o}]
FinishAdmission(o) ==
  /\ s.observer[o] = "admitted" /\ o \in s.begun
  /\ s' = Drop([s EXCEPT !.observer[o] = "setup"], {AdmissionOwner(o)})
AcquireTimerSetup ==
  /\ s.observer[1] = "setup" /\ s.phase # "Completed"
  /\ s' = [s EXCEPT !.observer[1] = "timerSetup", !.owners = @ \cup {"timerSetup"}]
CreateTimer ==
  /\ s.observer[1] = "timerSetup"
  /\ s' = [s EXCEPT !.observer[1] = "timerRegistered", !.timer = "armed"]
FinishTimerSetup ==
  /\ s.observer[1] = "timerRegistered"
  /\ s' = Drop([s EXCEPT !.observer[1] = "watching"], {"timerSetup"})
SkipSetup(o) ==
  /\ s.observer[o] = "setup" /\ (o = 2 \/ s.phase = "Completed")
  /\ s' = [s EXCEPT !.observer[o] = "watching"]
SealProducers ==
  /\ s.worker = "working" /\ ~s.sealed
  /\ s' = [s EXCEPT !.sealed = TRUE]
ReturnWorker ==
  /\ s.worker = "working" /\ s.sealed
  /\ s' = Drop([s EXCEPT !.worker = "returned",
       !.preInstance = s.start = "init", !.callbackAfterSeal = s.callback = "entered"], {"worker"})
CancelObserver(o) ==
  /\ s.observer[o] \in {"admitted","setup","timerSetup","timerRegistered","watching"}
  /\ s.result[o] = "none" /\ ~s.cancel[o]
  /\ s' = [s EXCEPT !.cancel[o] = TRUE, !.cancelInput[o] = TRUE,
                    !.cancel[3-o] = IF Mutation = "CrossCancel" THEN TRUE ELSE @,
                    !.interruptedBeforeDone[o] = s.phase # "Completed",
                    !.phase = IF Mutation = "CancelShared" /\ s.phase = "Stopping" THEN "Closed" ELSE @]
Deadline ==
  /\ s.observer[1] \in {"timerRegistered","watching"} /\ s.timer = "armed" /\ ~s.elapsed[1]
  /\ s' = [s EXCEPT !.elapsed[1] = TRUE, !.deadlineInput[1] = TRUE,
                    !.interruptedBeforeDone[1] = s.phase # "Completed"]
InventDeadline ==
  /\ Mutation = "InventDeadline" /\ s.observer[1] = "watching" /\ ~s.elapsed[1]
  /\ s' = [s EXCEPT !.elapsed[1] = TRUE]
Observe(o) ==
  /\ s.observer[o] = "watching" /\ s.result[o] = "none"
  /\ s.fault \/ s.phase = "Completed" \/ s.cancel[o] \/ s.elapsed[o]
  /\ LET verdict == IF s.fault THEN "Faulted" ELSE IF s.phase = "Completed" THEN "Completed"
                    ELSE IF s.cancel[o] THEN "Cancelled" ELSE "Deadline"
     IN s' = [s EXCEPT !.result[o] = verdict, !.hasPending[o] = s.owners # {},
        !.raw[o] = [fault |-> s.lostProof, done |-> s.phase = "Completed", cancel |-> s.cancelInput[o], deadline |-> s.deadlineInput[o]],
        !.observer[o] = IF verdict = "Completed" THEN "returned" ELSE "reporting",
        !.owners = IF verdict = "Completed" THEN @ ELSE @ \cup {ReportOwner(o)},
        !.completedOverInterrupt = @ \/ (verdict = "Completed" /\ s.interruptedBeforeDone[o])]
FinishReport(o) ==
  /\ s.observer[o] = "reporting"
  /\ s' = Drop([s EXCEPT !.observer[o] = "finally",
       !.reportWonZero = @ \/ (o = 1 /\ s.timer = "armed" /\ s.owners = {ReportOwner(o)})], {ReportOwner(o)})
ObserverFinally(o) ==
  /\ s.observer[o] = "finally"
  /\ LET take == o = 1 /\ s.timer = "armed"
         next == [s EXCEPT !.observer[o] = "returned",
            !.timer = IF take THEN "cleaning" ELSE @,
            !.timerPath = IF take THEN "observer" ELSE @,
            !.timerTakes = IF take THEN @ + 1 ELSE @,
            !.owners = IF take THEN @ \cup {"cleanup"} ELSE @]
     IN s' = next
ReturnCleanup ==
  /\ s.timer = "cleaning"
  /\ s' = Drop([s EXCEPT !.timer = "disposed"], {"cleanup"})
Fault ==
  /\ FaultMode /\ s.phase = "Stopping" /\ ~s.lostProof /\ s.owners # {}
  /\ s' = [s EXCEPT !.lostProof = TRUE, !.fault = TRUE, !.owners = @ \cup {"fault"}]
ClearFault ==
  /\ Mutation = "ClearFault" /\ s.fault
  /\ s' = Drop([s EXCEPT !.fault = FALSE], {"fault"})
MarkSuccessorLast ==
  /\ ~s.successorLast /\ s.owners = {"dispatch"} /\ s.phase = "Stopping"
  /\ s' = [s EXCEPT !.successorLast = TRUE]

Internal == RefuseInit \/ Accept \/ Abort \/ ReturnStart \/ PublishTerminal \/ AcquireDispatch \/ ReleasePredecessor
         \/ AcquireTimerSetup \/ CreateTimer \/ FinishTimerSetup
         \/ (\E o \in Observers : BeginStop(o) \/ FinishAdmission(o) \/ SkipSetup(o) \/ Observe(o) \/ FinishReport(o) \/ ObserverFinally(o))
External == Close \/ AdmitStart \/ EnterInit \/ ReturnInit \/ AdmitPhysical \/ EnterBody \/ ReturnBody
         \/ EnterCallback \/ RejectCallback \/ ReturnCallback \/ ReturnDispatch \/ SealProducers \/ ReturnWorker
         \/ Deadline \/ ReturnCleanup \/ Fault \/ MarkSuccessorLast
         \/ (\E o \in Observers : AdmitObserver(o) \/ CancelObserver(o))
Rest ==
  /\ (s.phase = "Completed" \/ (s.fault /\ s.owners = {"fault"} /\ s.timer \in {"absent","disposed"}))
  /\ \A o \in Observers : s.observer[o] \in {"new","returned"}
  /\ s.unit # "terminal" /\ (s.start \in {"new","init"} \/ s.startReturned)
  /\ UNCHANGED s
Next == Internal \/ External \/ Rest \/ EarlyPredecessor \/ ClearFault \/ InventDeadline
Spec == Init /\ [][Next]_vars

TypeAndReachability ==
  /\ s.phase \in Phases /\ s.owners \subseteq OwnerDomain
  /\ s.startAdmission \in Phases \cup {"none"} /\ s.initAdmission \in Phases \cup {"none"}
  /\ s.physicalAdmission \in Phases \cup {"none"} /\ s.callbackAdmission \in Phases \cup {"none"}
  /\ s.acceptPhase \in Phases \cup {"none"} /\ s.stopOrigin \in Phases \cup {"none"} /\ s.begun \subseteq Observers
  /\ s.start \in {"new","admitted","init","initialized","accepted","aborted","refused"}
  /\ s.unit \in {"absent","active","terminal","released"}
  /\ s.physical \in {"new","admitted","running","returned"}
  /\ s.callback \in {"new","entered","returned"} /\ s.dispatch \in {"none","needed","owned","returned"}
  /\ s.worker \in {"none","working","returned"} /\ s.timer \in {"absent","armed","cleaning","disposed"}
  /\ s.timerPath \in {"none","zero","observer"} /\ s.timerTakes \in 0..1 /\ s.stopCount \in 0..2
  /\ s.observer \in [Observers -> {"new","admitted","setup","timerSetup","timerRegistered","watching","reporting","finally","returned"}]
  /\ s.result \in [Observers -> {"none","Completed","Faulted","Cancelled","Deadline"}]
  /\ s.cancel \in [Observers -> BOOLEAN] /\ s.elapsed \in [Observers -> BOOLEAN]
  /\ s.cancelInput \in [Observers -> BOOLEAN] /\ s.deadlineInput \in [Observers -> BOOLEAN]
  /\ s.hasPending \in [Observers -> BOOLEAN] /\ s.interruptedBeforeDone \in [Observers -> BOOLEAN]
  /\ s.raw \in [Observers -> [fault : BOOLEAN, done : BOOLEAN, cancel : BOOLEAN, deadline : BOOLEAN]]
  /\ \A b \in {s.startReturned,s.accepted,s.aborted,s.enteredAfterStop,s.rejectedCallback,s.sealed,
                s.stopEver,s.fault,s.lostProof,s.stopAbandoned,s.closedAcceptance,s.preInstance,
                s.successorLast,s.callbackAfterSeal,s.completedOverInterrupt,s.reportWonZero} : b \in BOOLEAN
  /\ (C!NeedsInternal(s) => ENABLED <<Internal>>_s)
AdmissionSafety == C!AdmissionSafety(s)
AcceptanceAuthority == C!AcceptanceAuthority(s)
OwnershipConserved == C!OwnershipConserved(s)
StableQuiescence == C!StableQuiescence(s)
ObserverDecisions == C!ObserverDecisions(s)
StickyProof == C!StickyProof(s)
NoClosedAcceptance == ~s.closedAcceptance
NoDirectStop == ~(s.stopEver /\ s.stopOrigin = "Open")
NoPreInstance == ~(s.preInstance /\ s.start = "init" /\ s.worker = "returned" /\ "start" \in s.owners)
NoAcceptedBeforeStop == ~(s.accepted /\ s.startReturned /\ s.phase = "Stopping")
NoLateBodyEntry == ~s.enteredAfterStop
NoEnteredCallback == ~(s.callbackAfterSeal /\ s.callback = "entered" /\ s.worker = "returned")
NoSuccessorLast == ~s.successorLast
NoZeroCleanup == ~(s.timer = "cleaning" /\ s.timerPath = "zero" /\ s.owners = {"cleanup"})
NoObserverCleanup == ~(s.timer = "cleaning" /\ s.timerPath = "observer" /\ s.observer[1] = "returned")
NoReportZeroCleanup == ~(s.reportWonZero /\ s.timer = "cleaning" /\ s.timerPath = "zero")
NoObserverIsolation == ~(s.result[1] = "Cancelled" /\ s.observer[2] = "watching" /\ s.result[2] = "none" /\ s.phase = "Stopping")
NoCompletedPrecedence == ~s.completedOverInterrupt
NoHeldIncomplete == ~(s.result[1] = "Deadline" /\ s.physical = "running" /\ s.phase = "Stopping")
NoStickyFault == ~(s.lostProof /\ s.owners = {"fault"} /\ s.result[1] = "Faulted" /\ s.result[2] = "Faulted")
=============================================================================
