----------------------- MODULE EphemeralAttemptElection -----------------------
EXTENDS Naturals, Sequences
CONSTANT Mutation
VARIABLE s
vars == <<s>>
C == INSTANCE AttemptElectionContract
Actors == {"body","timer","fallback"}
Outcomes == {"success","returned","thrown","fault","cancel"}
Business == {"success","returned","thrown"}
Init == \E outcome \in Outcomes :
  s = [now |-> 0, outcome |-> outcome, winner |-> "none", published |-> "none",
       phase |-> [w \in Actors |-> "idle"], local |-> [w \in Actors |-> "none"],
       visits |-> <<>>, elections |-> <<>>, dispatches |-> 0,
       publisher |-> "none", hooksReturned |-> {}, remaining |-> FALSE, rearmed |-> FALSE,
       finishedInHook |-> FALSE, fallbackInHook |-> FALSE, dueBeforePhysical |-> FALSE,
       early |-> FALSE, due |-> FALSE, physical |-> FALSE,
       verdict |-> "pending", marker |-> 17, downstream |-> FALSE]

Tick == /\ s.now < 2 /\ s' = [s EXCEPT !.now = @ + 1]
\* Gate visit is atomic. Time in a retained-winner visit is ghost observation only:
\* production returns before GetUtcNow in that case.
Gate(w, base) ==
  LET isTimer == w = "timer"
      repeat == Mutation = "RepeatTimeoutHook" /\ w = "fallback" /\ s.winner = "deadline"
                /\ s.phase["timer"] = "hook"
      replace == Mutation = "OverwriteWinner" /\ isTimer /\ s.now >= 1
      run == s.winner = "none" \/ repeat \/ replace
      expires == IF Mutation = "StrictGreaterExpiry" THEN s.now > 1 ELSE s.now >= 1
      choose == run /\ (~isTimer \/ expires)
      win == IF expires \/ Mutation = "PrematureTimeout" THEN "deadline" ELSE "result"
  IN s' = [base EXCEPT
      !.visits = Append(@, [source |-> w, time |-> s.now]),
      !.winner = IF choose THEN win ELSE @,
      !.elections = IF choose THEN Append(@, win) ELSE @,
      !.remaining = IF isTimer THEN (~choose /\ s.winner = "none" /\ s.now = 0) ELSE @,
      !.fallbackInHook = @ \/ (w = "fallback" /\ s.phase["timer"] = "hook"),
      !.local[w] = IF choose THEN win ELSE s.winner,
      !.phase[w] = IF choose THEN (IF win = "deadline" THEN "dispatch" ELSE "notify") ELSE "returned"]

ObserveBody == /\ s.outcome \in Business /\ s.phase["body"] = "idle"
               /\ Gate("body", s)
CompleteWrapper == /\ s.outcome \in {"fault","cancel"} /\ ~s.physical
                   /\ s' = [s EXCEPT !.physical = TRUE, !.finishedInHook = s.phase["timer"] = "hook"]
EarlyTimer == /\ s.now = 0 /\ ~s.early /\ s.phase["timer"] = "idle"
              /\ Gate("timer", [s EXCEPT !.early = TRUE])
DueTimer == /\ s.now >= 1 /\ ~s.due /\ s.phase["timer"] = "idle"
            /\ Gate("timer", [s EXCEPT !.due = TRUE, !.dueBeforePhysical = s.winner = "result" /\ ~s.physical])
ResetTimer == /\ s.phase["timer"] = "returned"
              /\ s' = [s EXCEPT !.phase["timer"] = "finished"]
RearmTimer == /\ s.phase["timer"] = "finished" /\ s.remaining /\ ~s.rearmed /\ ~s.due
              /\ s' = [s EXCEPT !.phase["timer"] = "idle", !.rearmed = TRUE, !.remaining = FALSE]
Dispatch(w) == /\ s.phase[w] = "dispatch"
               /\ s' = [s EXCEPT !.dispatches = @ + 1, !.phase[w] = "hook"]
ReturnHook(w) == /\ s.phase[w] = "hook"
                 /\ s' = [s EXCEPT !.phase[w] = "notify", !.hooksReturned = @ \cup {w}]
Publish(w) == /\ s.phase[w] = "notify"
              /\ s' = [s EXCEPT !.published = IF @ = "none" THEN s.local[w] ELSE @,
                                  !.publisher = IF s.published = "none" THEN w ELSE @,
                                  !.phase[w] = "returned"]
FinishPhysical == /\ s.outcome \in Business /\ ~s.physical /\ s.phase["body"] = "returned"
                  /\ s' = [s EXCEPT !.physical = TRUE, !.finishedInHook = s.phase["timer"] = "hook"]
Fallback == /\ s.physical /\ s.published = "none" /\ s.phase["fallback"] = "idle"
            /\ IF Mutation = "WrapperBypassesElection" /\ s.outcome \in {"fault","cancel"}
                  /\ s.phase["timer"] = "hook"
                  THEN s' = [s EXCEPT !.phase["fallback"] = "returned", !.verdict = s.outcome]
                  ELSE Gate("fallback", s)
Consume == /\ s.verdict = "pending"
           /\ s.published # "none"
           /\ (s.published = "deadline" \/ s.physical)
           /\ LET verdict == IF s.published = "deadline" THEN "timeout" ELSE s.outcome
              IN s' = [s EXCEPT !.verdict = verdict,
                         !.marker = IF verdict = "success" THEN 99 ELSE 17,
                         !.downstream = verdict = "success"]
LosingPublication == /\ Mutation = "PublishLosingMarker" /\ s.outcome = "success"
                     /\ s.winner = "deadline" /\ s.physical /\ s.marker = 17
                     /\ s' = [s EXCEPT !.marker = 99, !.downstream = TRUE]
Internal == ResetTimer \/ RearmTimer \/ Consume \/ Fallback \/
            (\E w \in Actors : Dispatch(w) \/ Publish(w))
External == Tick \/ ObserveBody \/ CompleteWrapper \/ EarlyTimer \/ DueTimer \/ FinishPhysical
            \/ (\E w \in Actors : ReturnHook(w))
\* Never add an idle self-loop when a known internal transition is required.
Quiet == /\ ~C!NeedsInternal(s) /\ ~ENABLED <<Internal>>_s /\ UNCHANGED s
Next == Internal \/ External \/ LosingPublication \/ Quiet
Spec == Init /\ [][Next]_vars

TypeAndReachability ==
  /\ s.now \in 0..2 /\ s.outcome \in Outcomes
  /\ s.winner \in {"none","result","deadline"}
  /\ s.published \in {"none","result","deadline"}
  /\ s.phase \in [Actors -> {"idle","dispatch","hook","notify","returned","finished"}]
  /\ s.local \in [Actors -> {"none","result","deadline"}]
  /\ s.publisher \in Actors \cup {"none"} /\ s.hooksReturned \subseteq Actors
  /\ s.remaining \in BOOLEAN /\ s.rearmed \in BOOLEAN
  /\ s.finishedInHook \in BOOLEAN /\ s.fallbackInHook \in BOOLEAN /\ s.dueBeforePhysical \in BOOLEAN
  /\ s.early \in BOOLEAN /\ s.due \in BOOLEAN /\ s.physical \in BOOLEAN
  /\ s.downstream \in BOOLEAN /\ s.dispatches \in 0..4
  /\ s.verdict \in Outcomes \cup {"pending","timeout"}
  /\ Len(s.visits) <= 4 /\ Len(s.elections) <= 4
  /\ s.visits \in Seq([source : Actors, time : 0..2])
  /\ s.elections \in Seq({"result","deadline"})
  /\ (s.outcome \in Business /\ s.physical => s.phase["body"] = "returned")
  /\ (s.outcome \notin Business => s.phase["body"] = "idle")
  /\ (C!NeedsInternal(s) => ENABLED <<Internal>>_s)
ImmutableElection == C!ImmutableElection(s)
DeadlineEligibility == C!DeadlineEligibility(s)
CausePreserved == C!CausePreserved(s)
AuthorizedPublication == C!AuthorizedPublication(s)
SingleTimeoutDispatch == C!SingleTimeoutDispatch(s)

NoTimelyResult == ~(s.verdict = "success" /\ s.marker = 99)
NoEqualityWithoutTimer == ~(s.verdict = "timeout" /\ ~s.early /\ ~s.due /\
                            \E i \in DOMAIN s.visits : s.visits[i].source = "body" /\ s.visits[i].time = 1)
NoWrapperGap == ~(s.phase["timer"] = "hook" /\ s.physical /\
                 s.finishedInHook /\ s.fallbackInHook /\
                 s.outcome \in {"fault","cancel"} /\ s.phase["fallback"] = "returned" /\ s.verdict = "pending")
NoBusinessGap == ~(s.phase["timer"] = "hook" /\ s.physical /\ s.outcome \in Business /\
                  s.finishedInHook /\ s.fallbackInHook /\
                  s.phase["fallback"] = "returned" /\ s.verdict = "pending")
NoStableResult == ~(s.verdict = "success" /\ s.due /\ s.dueBeforePhysical /\
                    \E i \in DOMAIN s.visits : s.visits[i].source = "timer" /\ s.visits[i].time >= 1)
NoLateThrow == ~(s.verdict = "timeout" /\ s.outcome = "thrown" /\ s.physical /\
                 C!FirstVisit(s) # 0 /\ s.visits[C!FirstVisit(s)].source = "timer")
NoEarlyRearm == ~(s.early /\ s.due /\ s.verdict = "timeout")
NoFaultGap == s.outcome # "fault" \/ NoWrapperGap
NoCancelGap == s.outcome # "cancel" \/ NoWrapperGap
NoSuccessGap == s.outcome # "success" \/ NoBusinessGap
NoThrowGap == s.outcome # "thrown" \/ NoBusinessGap
NoBodyHook == ~(s.phase["body"] = "hook" /\ ~s.physical /\ s.published = "none")
=============================================================================
