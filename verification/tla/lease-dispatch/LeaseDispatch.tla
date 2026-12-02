--------------------------- MODULE LeaseDispatch ---------------------------
EXTENDS Integers, Sequences, FiniteSets, TLC
CONSTANTS Layouts, Fault, Goal
VARIABLE s
vars == <<s>>

(* Finite two-reader causal experiment. Native W, local handles, actual entries,
   external actor stop and G reuse are independent observations. No refinement,
   arbitrary retry bound or liveness theorem is claimed. *)
Drivers == {"a1", "a2", "b"}
Root(d) == IF d = "b" THEN "B" ELSE "A"
Original == [op |-> "op", ordinal |-> 1, deadline |-> 30,
             token |-> "A", group |-> {"X1.g2", "Y2.g1"}]
NextCoordinate == [Original EXCEPT !.ordinal = 2, !.deadline = 60]
EmptySlot == [state |-> "Empty", ref |-> "none", claimant |-> "none", base |-> 0, ack |-> 0, coordinate |-> Original]
EmptyRead == [valid |-> FALSE, w |-> 0, coordinate |-> Original, phase |-> "Held", afterLoss |-> FALSE, afterAbort |-> FALSE, lossCAS |-> FALSE, abortCAS |-> FALSE]
EmptyProposal == [state |-> "Empty", base |-> 0, coordinate |-> Original]
EmptyClaim == [pending |-> FALSE, ref |-> "none", acknowledged |-> FALSE, firstUse |-> FALSE]
EmptyResult == [valid |-> FALSE, w |-> 0, phase |-> "Held", coordinate |-> Original, fresh |-> FALSE, afterLoss |-> FALSE, afterAbort |-> FALSE]
SeededLayouts == {"LostAck", "PostEntry", "Failure", "Expiry", "LateAck", "StaleReader", "ResultRace", "Confirm"}
Initial == \E layout \in Layouts :
    LET seeded == layout # "Admission"
        slotA == CASE layout = "LateAck" -> [EmptySlot EXCEPT !.state = "Pending", !.ref = "a1"]
                     [] layout = "StaleReader" -> [EmptySlot EXCEPT !.state = "Ready", !.ref = "a2", !.base = 1, !.ack = 2, !.coordinate = NextCoordinate]
                     [] OTHER -> EmptySlot
    IN s = [layout |-> layout, w |-> IF layout = "StaleReader" THEN 2 ELSE IF seeded THEN 1 ELSE 0,
       coordinate |-> IF layout = "StaleReader" THEN NextCoordinate ELSE Original,
       phase |-> IF layout \in {"Failure", "Confirm"} THEN "AmbiguousHeld" ELSE "Held",
       status |-> IF seeded THEN "InFlight" ELSE "Before",
       slots |-> [r \in {"A", "B"} |-> IF r = "A" THEN slotA ELSE EmptySlot],
       proposals |-> [d \in Drivers |-> IF d = "a1" /\ layout \in {"LateAck", "StaleReader"}
                         THEN [EmptyProposal EXCEPT !.state = "Committed"] ELSE EmptyProposal],
       readers |-> [d \in Drivers |-> IF d = "a1" /\ layout = "StaleReader"
                         THEN [EmptyRead EXCEPT !.valid = TRUE, !.w = 1] ELSE EmptyRead],
       claims |-> [d \in Drivers |-> EmptyClaim], results |-> [d \in Drivers |-> EmptyResult], active |-> {}, entered |-> {}, entries |-> IF layout = "PostEntry" THEN <<[w |-> 1, phase |-> "Held", coordinate |-> Original, fresh |-> TRUE, acked |-> TRUE, firstUse |-> TRUE, driver |-> "seed", afterLoss |-> FALSE, afterAbort |-> FALSE]>> ELSE <<>>,
       spent |-> {}, retired |-> IF layout = "StaleReader" THEN {"a1"} ELSE {}, aliveA |-> TRUE,
       external |-> layout \in {"PostEntry", "Failure", "Expiry", "Confirm"}, jobStarted |-> layout \in {"PostEntry", "Failure", "Expiry", "Confirm"},
       independentJob |-> layout \in {"PostEntry", "Failure", "Expiry", "Confirm"}, bodyReturned |-> FALSE, abortedCommitted |-> FALSE,
       recoveredCommitted |-> FALSE, abortRecoveredCommitted |-> FALSE, driftBeforeClaim |-> FALSE, staleBeforeClaim |-> FALSE,
       deferredRef |-> "none", completedRef |-> "none", deadlineClaim |-> EmptySlot, badDuplicateFailure |-> FALSE,
       held |-> TRUE,
       receipt |-> FALSE, receiptExact |-> TRUE, rival |-> FALSE,
       acked |-> IF layout = "StaleReader" THEN {"a2"} ELSE {}, deferred |-> {}, conflict |-> {},
       drift |-> FALSE, expired |-> layout = "Expiry", badRevival |-> FALSE,
       badStaleClear |-> FALSE, badCAS |-> FALSE, parent |-> FALSE, failed |-> FALSE,
       stopped |-> FALSE, wrongRejected |-> FALSE, completedFresh |-> FALSE,
       consumedFresh |-> FALSE, claimAtDeadline |-> FALSE, readOnce |-> {}, lateAfterSuccessor |-> FALSE, badOverwrite |-> FALSE, lateAckObserved |-> FALSE, equalPrepared |-> FALSE, postCommitDeferred |-> FALSE, resultRejected |-> FALSE, recoveryRejected |-> FALSE]

Live(d) == Root(d) = "B" \/ s.aliveA
Busy(d) == LET slot == s.slots[Root(d)] IN
    slot.state \in {"Pending", "Claimed"} /\ slot.coordinate = s.coordinate
CanAct == s.w < 6
Prepare(d) == /\ s.layout = "Admission" /\ d # "b" /\ s.proposals[d].state = "Empty"
    /\ s.status = "Before" /\ Live(d)
    /\ s' = [s EXCEPT !.proposals[d] = [state |-> "Prepared", base |-> s.w, coordinate |-> s.coordinate]]
Reserve(d) == /\ s.proposals[d].state = "Prepared" /\ Live(d)
    /\ s.slots[Root(d)].state = "Empty"
    /\ s' = [s EXCEPT !.slots[Root(d)] = [state |-> "Pending", ref |-> d, claimant |-> "none", base |-> s.proposals[d].base, ack |-> 0, coordinate |-> s.proposals[d].coordinate], !.proposals[d].state = "Reserved"]
Defer(d) == /\ Live(d) /\ Busy(d) /\ d # (IF s.slots[Root(d)].state = "Claimed" THEN s.slots[Root(d)].claimant ELSE s.slots[Root(d)].ref) /\ d \notin s.deferred
    /\ s' = [s EXCEPT !.deferred = @ \cup {d}, !.claimAtDeadline = @ \/ (s.expired /\ s.slots[Root(d)].state = "Claimed"),
              !.deadlineClaim = IF s.expired /\ s.slots[Root(d)].state = "Claimed" THEN s.slots[Root(d)] ELSE @,
              !.equalPrepared = @ \/ (s.status = "Before" /\ s.proposals[d].state = "Prepared"),
              !.deferredRef = IF s.status = "Before" /\ s.proposals[d].state = "Prepared" THEN s.slots[Root(d)].ref ELSE @,
              !.postCommitDeferred = @ \/ (s.status = "InFlight" /\ s.slots[Root(d)].state = "Pending")]
NativeAdmission(d) == /\ Live(d) /\ s.proposals[d].state = "Reserved"
    /\ s.w = s.proposals[d].base /\ s.status = "Before"
    /\ s' = [s EXCEPT !.w = @ + 1, !.status = "InFlight", !.proposals[d].state = "Committed"]
Ack(d) == /\ Live(d) /\ s.proposals[d].state = "Committed"
    /\ LET slot == s.slots[Root(d)]
            exact == slot.state = "Pending" /\ slot.ref = d
            candidate == IF exact \/ (Fault = "ResurrectAck" /\ slot.state = "Empty")
                         THEN [slot EXCEPT !.state = "Ready", !.ref = d, !.ack = s.proposals[d].base + 1, !.coordinate = s.proposals[d].coordinate] ELSE slot
        IN s' = [s EXCEPT !.acked = @ \cup {d}, !.proposals[d].state = "Acked", !.slots[Root(d)] = candidate,
              !.badRevival = @ \/ (candidate.state = "Ready" /\ candidate.ref \in s.retired),
              !.lateAckObserved = @ \/ d \in s.retired,
              !.lateAfterSuccessor = @ \/ (d \in s.retired /\ "a2" \in s.spent)]
Abort(d) == /\ Live(d) /\ s.proposals[d].state \in {"Reserved", "Committed"}
    /\ s' = [s EXCEPT !.proposals[d].state = "Failed", !.abortedCommitted = @ \/ s.proposals[d].state = "Committed", !.retired = @ \cup {d},
                      !.slots[Root(d)] = IF s.slots[Root(d)].ref = d THEN EmptySlot ELSE @]
Claim(d) == /\ Live(d) /\ s.status = "InFlight" /\ ~s.expired /\ s.phase = "Held"
    /\ s.slots[Root(d)].state = "Ready" /\ s.slots[Root(d)].coordinate = s.coordinate
    /\ s.slots[Root(d)].ack <= s.w /\ Len(s.entries) < 2 /\ d \notin s.active /\ ~s.claims[d].pending
    /\ LET ref == s.slots[Root(d)].ref
        IN s' = [s EXCEPT !.slots[Root(d)].state = IF Fault = "ReuseWitness" THEN "Ready" ELSE "Claimed", !.slots[Root(d)].claimant = d,
                  !.spent = @ \cup {ref}, !.consumedFresh = TRUE,
                  !.driftBeforeClaim = @ \/ s.drift, !.staleBeforeClaim = @ \/ "a1" \in s.conflict,
                  !.claims[d] = [pending |-> TRUE, ref |-> ref, acknowledged |-> ref \in s.acked, firstUse |-> ref \notin s.spent],
                  !.results[d] = [valid |-> FALSE, w |-> s.w, phase |-> s.phase, coordinate |-> s.coordinate, fresh |-> TRUE, afterLoss |-> FALSE, afterAbort |-> FALSE]]
EnterFresh(d) == /\ Live(d) /\ s.claims[d].pending /\ ~s.expired /\ Len(s.entries) < 2
    /\ s.status = "InFlight" /\ s.w = s.results[d].w /\ s.phase = "Held"
    /\ s.slots[Root(d)].ref = s.claims[d].ref /\ s.slots[Root(d)].claimant = d
    /\ s.slots[Root(d)].state \in {"Claimed", "Ready"}
    /\ s' = [s EXCEPT !.active = @ \cup {d}, !.entered = @ \cup {d}, !.claims[d].pending = FALSE,
                  !.external = IF ~s.jobStarted THEN TRUE ELSE @, !.jobStarted = TRUE,
                  !.entries = Append(@, [w |-> s.w, phase |-> s.phase, coordinate |-> s.coordinate,
                      fresh |-> TRUE, acked |-> s.claims[d].acknowledged, firstUse |-> s.claims[d].firstUse,
                      driver |-> d, afterLoss |-> FALSE, afterAbort |-> FALSE])]
ReadRecovery(d) == /\ Live(d) /\ s.status = "InFlight" /\ ~s.readers[d].valid /\ d \notin s.readOnce /\ d # "a2" /\ d \notin s.entered
    /\ ~Busy(d) /\ ~(s.slots[Root(d)].state = "Ready" /\ s.slots[Root(d)].coordinate = s.coordinate)
    /\ s' = [s EXCEPT !.readOnce = @ \cup {d}, !.readers[d] = [valid |-> TRUE, w |-> s.w, coordinate |-> s.coordinate, phase |-> s.phase, afterLoss |-> ~s.aliveA, afterAbort |-> s.abortedCommitted, lossCAS |-> FALSE, abortCAS |-> FALSE]]
SiblingDrift == /\ CanAct /\ s.status = "InFlight" /\ ~s.drift
    /\ s' = [s EXCEPT !.w = @ + 1, !.drift = TRUE]
AmbiguityCAS(d) == /\ Live(d) /\ s.readers[d].valid /\ ~Busy(d) /\ CanAct
    /\ s.readers[d].phase = "Held"
    /\ ((s.w = s.readers[d].w /\ s.status = "InFlight") \/ Fault = "RecoveryWithoutCAS")
    /\ s' = [s EXCEPT !.w = @ + 1, !.phase = "AmbiguousHeld", !.independentJob = TRUE, !.status = "InFlight",
             !.coordinate = s.readers[d].coordinate,
             !.badCAS = @ \/ (s.w # s.readers[d].w \/ s.status # "InFlight"),
             !.badOverwrite = @ \/ (s.status # "InFlight" \/ s.coordinate # s.readers[d].coordinate),
             !.readers[d].w = s.w + 1, !.readers[d].phase = "AmbiguousHeld",
             !.readers[d].lossCAS = s.readers[d].afterLoss /\ ~s.aliveA,
             !.readers[d].abortCAS = s.readers[d].afterAbort /\ s.abortedCommitted]
RecoverEntry(d) == /\ Live(d) /\ ~s.expired /\ s.readers[d].valid /\ ~Busy(d)
    /\ s.status = "InFlight" /\ s.w = s.readers[d].w /\ s.coordinate = s.readers[d].coordinate
    /\ (s.phase = "AmbiguousHeld" \/ Fault = "SkipAmbiguity")
    /\ Len(s.entries) < 2 /\ d \notin s.entered
    /\ s' = [s EXCEPT !.active = @ \cup {d}, !.entered = @ \cup {d}, !.external = IF ~s.jobStarted THEN TRUE ELSE @, !.jobStarted = TRUE,
          !.entries = Append(@, [w |-> s.w, phase |-> s.phase, coordinate |-> IF Fault = "RebindCoordinate" THEN NextCoordinate ELSE s.coordinate,
                                fresh |-> FALSE, acked |-> FALSE, firstUse |-> FALSE, driver |-> d, afterLoss |-> s.readers[d].lossCAS, afterAbort |-> s.readers[d].abortCAS]),
          !.results[d] = [valid |-> FALSE, w |-> s.w, phase |-> s.phase, coordinate |-> s.coordinate, fresh |-> FALSE, afterLoss |-> s.readers[d].lossCAS, afterAbort |-> s.readers[d].abortCAS]]
ReturnBody(d) == /\ d \in s.active
    /\ s' = [s EXCEPT !.active = @ \ {d}, !.results[d].valid = TRUE,
                      !.bodyReturned = TRUE, !.external = IF s.results[d].fresh /\ ~s.independentJob THEN FALSE ELSE @,
                      !.stopped = @ \/ (s.results[d].fresh /\ ~s.independentJob)]
CompleteCAS(d) == /\ Live(d) /\ s.results[d].valid /\ CanAct /\ ~s.expired
    /\ ((s.w = s.results[d].w /\ s.status = "InFlight") \/ Fault = "ResultWithoutCAS")
    /\ s' = [s EXCEPT !.w = @ + 1, !.status = "Done", !.results[d].valid = FALSE,
              !.phase = IF s.results[d].phase = "Held" THEN "Released" ELSE "Quarantined",
              !.badCAS = @ \/ (s.w # s.results[d].w \/ s.status # "InFlight"),
              !.completedFresh = s.results[d].fresh, !.completedRef = IF s.results[d].fresh THEN s.claims[d].ref ELSE @,
              !.recoveredCommitted = @ \/ (~s.results[d].fresh /\ s.results[d].afterLoss),
              !.abortRecoveredCommitted = @ \/ (~s.results[d].fresh /\ s.results[d].afterAbort)]
RejectStaleResult(d) == /\ s.results[d].valid /\ s.w # s.results[d].w
    /\ s' = [s EXCEPT !.results[d].valid = FALSE, !.conflict = @ \cup {d}, !.resultRejected = @ \/ (s.results[d].phase = "Held" /\ s.phase \in {"AmbiguousHeld", "Quarantined"})]
RejectStaleRecovery(d) == /\ s.readers[d].valid /\ s.w # s.readers[d].w /\ ~s.recoveryRejected
    /\ s' = [s EXCEPT !.recoveryRejected = s.status = "Done" /\ s.phase = "Released", !.readers[d].valid = FALSE]
RetireResult(d) == /\ s.slots[Root(d)].state = "Claimed" /\ s.slots[Root(d)].claimant = d
    /\ d \notin s.active /\ ~s.results[d].valid /\ ~s.claims[d].pending
    /\ s' = [s EXCEPT !.retired = @ \cup {s.slots[Root(d)].ref}, !.slots[Root(d)] = EmptySlot]
CancelStaleClaim(d) == /\ s.claims[d].pending
    /\ (s.w # s.results[d].w \/ s.status # "InFlight" \/ ~Live(d))
    /\ s' = [s EXCEPT !.claims[d].pending = FALSE]
HostLoss == /\ s.aliveA /\ (s.layout \in {"PostEntry", "LostAck"} \/ "a1" \in s.entered)
    /\ s' = [s EXCEPT !.aliveA = FALSE, !.active = @ \ {"a1", "a2"}, !.claims["a1"].pending = FALSE, !.claims["a2"].pending = FALSE,
              !.retired = @ \cup {s.slots["A"].ref}, !.slots["A"] = EmptySlot]
ObserveTerminal == /\ s.status = "Done" /\ s.slots["A"].state # "Empty"
    /\ s' = [s EXCEPT !.retired = @ \cup {s.slots["A"].ref}, !.slots["A"] = EmptySlot, !.claims["a1"].pending = FALSE, !.claims["a2"].pending = FALSE]
ObserveStale == /\ s.layout = "StaleReader" /\ s.readers["a1"].valid
    /\ s.slots["A"].ref = "a2" /\ "a1" \notin s.conflict
    /\ LET old == s.slots["A"]
            candidate == IF Fault = "StaleClear" \/ s.readers["a1"].w >= old.ack THEN EmptySlot ELSE old
        IN s' = [s EXCEPT !.conflict = @ \cup {"a1"}, !.slots["A"] = candidate,
                    !.badStaleClear = s.readers["a1"].w < old.ack /\ candidate.state = "Empty"]
Deadline == /\ s.status = "InFlight" /\ ~s.expired
    /\ s' = [s EXCEPT !.expired = TRUE]
LocalMaySettle(d) == LET slot == s.slots[Root(d)] IN
    slot.state # "Pending" /\ (slot.state # "Claimed" \/ slot.claimant = d)
FailChild(d) == /\ s.status = "InFlight" /\ CanAct /\ d \notin s.active
    /\ Live(d) /\ (LocalMaySettle(d) \/ Fault = "IgnoreLocalClaim")
    /\ (s.layout \in {"Failure", "Confirm"} \/ (s.expired /\ (s.phase = "AmbiguousHeld" \/
          (s.slots[Root(d)].state = "Claimed" /\ s.slots[Root(d)].claimant = d))))
    /\ s' = [s EXCEPT !.w = @ + 1, !.status = "ChildFailed", !.failed = TRUE, !.claims[d].pending = FALSE,
              !.badDuplicateFailure = @ \/ ~LocalMaySettle(d),
              !.phase = IF Fault = "LoseFailureTransfer" THEN "Missing" ELSE "Quarantined"]
ParentMerge == /\ s.status = "ChildFailed" /\ ~s.parent /\ CanAct
    /\ s' = [s EXCEPT !.w = @ + 1, !.parent = TRUE, !.status = "Done"]
ReleaseG == /\ s.held /\ (s.phase = "Released" \/ (Fault = "ReleaseFailedHolder" /\ s.failed))
    /\ s' = [s EXCEPT !.held = FALSE]
StopExternal == /\ s.external /\ s.active = {} /\ ~s.stopped
    /\ s' = [s EXCEPT !.external = FALSE, !.stopped = TRUE]
ConfirmationInput(token, group) == /\ s.phase = "Quarantined" /\ ~s.receipt
    /\ LET exact == token = "A" /\ group = Original.group
            stopAccepted == (s.stopped /\ ~s.external) \/ (Fault = "TrustBodyReturn" /\ s.bodyReturned)
            accepted == stopAccepted /\ (exact \/ Fault = "WrongConfirmation")
        IN /\ stopAccepted
           /\ (accepted \/ ~s.wrongRejected)
           /\ s' = [s EXCEPT !.held = IF accepted THEN FALSE ELSE @, !.receipt = accepted,
                 !.receiptExact = exact, !.wrongRejected = @ \/ (~exact /\ ~accepted)]
AcquireRival == /\ ~s.held /\ ~s.rival
    /\ s' = [s EXCEPT !.rival = TRUE]
Next == (\E d \in Drivers : Prepare(d) \/ Reserve(d) \/ Defer(d) \/ NativeAdmission(d) \/ Ack(d) \/ Abort(d) \/ Claim(d) \/ EnterFresh(d) \/ ReadRecovery(d) \/ AmbiguityCAS(d) \/ RecoverEntry(d) \/ ReturnBody(d) \/ CompleteCAS(d) \/ RejectStaleResult(d) \/ RejectStaleRecovery(d) \/ RetireResult(d) \/ CancelStaleClaim(d) \/ FailChild(d))
    \/ SiblingDrift \/ HostLoss \/ ObserveTerminal \/ ObserveStale \/ Deadline \/ ParentMerge
    \/ ReleaseG \/ StopExternal \/ (\E token \in {"A", "wrong"}, group \in {Original.group, {"X1.g2"}} : ConfirmationInput(token, group)) \/ AcquireRival
Spec == Initial /\ [][Next]_vars

EntryAuthority == \A i \in 1..Len(s.entries) : LET e == s.entries[i] IN
    (e.fresh /\ e.acked /\ e.firstUse) \/ (~e.fresh /\ e.phase = "AmbiguousHeld")
NoFreshReuse == \A i \in 1..Len(s.entries) : s.entries[i].fresh => s.entries[i].firstUse
OriginalCoordinates == \A i \in 1..Len(s.entries) : s.entries[i].coordinate = s.coordinate
FailedOwnerQuarantined == s.failed => s.phase = "Quarantined"
ExternalExclusion == s.external => ~s.rival
ExactConfirmation == s.receipt => s.receiptExact /\ s.stopped /\ ~s.external
NoResurrection == ~s.badRevival
NewerHeadPreserved == ~s.badOverwrite
NewerWitnessPreserved == ~s.badStaleClear
ExpectedWPreserved == ~s.badCAS
NoDuplicateFailure == ~s.badDuplicateFailure
PendingClaimInstalled == \A d \in Drivers : s.claims[d].pending =>
    s.slots[Root(d)].ref = s.claims[d].ref /\ s.slots[Root(d)].claimant = d /\ s.slots[Root(d)].state = "Claimed"
GoalReached == CASE Goal = "Fresh" -> s.completedFresh /\ s.rival
    [] Goal = "LostAck" -> s.recoveredCommitted /\ s.phase = "Quarantined"
    [] Goal = "PostEntry" -> s.layout = "PostEntry" /\ s.recoveredCommitted /\ Len(s.entries) = 2 /\ s.phase = "Quarantined"
    [] Goal = "SiblingDrift" -> s.driftBeforeClaim /\ s.consumedFresh
    [] Goal = "LateAck" -> s.lateAckObserved /\ s.status = "Done"
    [] Goal = "StaleReader" -> s.layout = "StaleReader" /\ s.staleBeforeClaim /\ s.consumedFresh
    [] Goal = "EqualPending" -> s.layout = "Admission" /\ s.equalPrepared /\ s.completedFresh /\ s.completedRef = s.deferredRef
    [] Goal = "PendingAbort" -> s.abortRecoveredCommitted /\ s.phase = "Quarantined"
    [] Goal = "ClaimedDeadline" -> s.claimAtDeadline /\ s.status = "InFlight" /\ s.slots["A"] = s.deadlineClaim /\ s.claims[s.deadlineClaim.claimant].pending
    [] Goal = "LateAfterSuccessor" -> s.lateAfterSuccessor
    [] Goal = "PostCommitPending" -> s.postCommitDeferred /\ s.completedFresh
    [] Goal = "ResultRejected" -> s.resultRejected
    [] Goal = "RecoveryRejected" -> s.recoveryRejected
    [] Goal = "AmbiguousClaimedDeadline" -> s.claimAtDeadline /\ s.phase = "AmbiguousHeld" /\ s.status = "InFlight" /\ s.slots["A"] = s.deadlineClaim /\ s.claims[s.deadlineClaim.claimant].pending
    [] Goal = "Expired" -> s.layout = "Expiry" /\ s.failed /\ Len(s.entries) = 0 /\ s.phase = "Quarantined"
    [] Goal = "Parent" -> s.parent /\ s.phase = "Quarantined"
    [] Goal = "WrongRejected" -> s.wrongRejected /\ s.receipt /\ s.rival
    [] OTHER -> FALSE
NoClaimedDeadlineWitness == ~GoalReached
NoEqualPendingWitness == ~GoalReached
NoExpiredWitness == ~GoalReached
NoFreshWitness == ~GoalReached
NoLateAckWitness == ~GoalReached
NoLateAfterSuccessorWitness == ~GoalReached
NoLostAckWitness == ~GoalReached
NoParentWitness == ~GoalReached
NoPendingAbortWitness == ~GoalReached
NoPostCommitPendingWitness == ~GoalReached
NoPostEntryWitness == ~GoalReached
NoRecoveryRejectedWitness == ~GoalReached
NoResultRejectedWitness == ~GoalReached
NoReuseWitness == ~GoalReached
NoSiblingDriftWitness == ~GoalReached
NoStaleReaderWitness == ~GoalReached
NoWrongRejectedWitness == ~GoalReached
NoAmbiguousClaimedDeadlineWitness == ~GoalReached
WitnessAbsent == ~GoalReached
=============================================================================
