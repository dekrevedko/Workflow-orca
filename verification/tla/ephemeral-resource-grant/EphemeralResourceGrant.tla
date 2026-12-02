------------------------- MODULE EphemeralResourceGrant -------------------------
EXTENDS Naturals, FiniteSets
CONSTANTS Mode, Mutation
ASSUME Mode \in {"Single","Replacement","Consecutive"}
VARIABLE s
vars == <<s>>
C == INSTANCE ResourceGrantContract
G == {1,2}
R == {"A","B"}
Req(g) == IF g = 1 THEN "A" ELSE "B"
Init == s = [tasks |-> {}, stage |-> [g \in G |-> "new"], current |-> 0,
  holders |-> R, wake |-> FALSE, private |-> {}, map |-> 0, held |-> {}, granted |-> {},
  releases |-> [g \in 0..2 |-> 0], lane |-> 3, rolledBack |-> FALSE,
  transferred |-> {}, blockAtTransfer |-> [g \in G |-> 0],
  bodyLive |-> {}, bodyEver |-> {}, bodyDone |-> {}, bodyResource |-> [g \in G |-> "none"],
  inbox |-> Mode = "Single", contextEvent |-> [g \in G |-> FALSE],
  terminal |-> FALSE, terminalReason |-> "none", operatorRequest |-> FALSE, tokenCancelled |-> FALSE,
  resumeFailure |-> {}, mapAfterTerminal |-> FALSE, bodyAfterTerminal |-> FALSE,
  receipt |-> FALSE, holderAtReceipt |-> FALSE, queuedBeforeFence |-> FALSE,
  tokenRejected |-> FALSE, tokenRejectAt |-> "none", terminalRejected |-> FALSE,
  outerRejected |-> FALSE, outerSawTerminal |-> [g \in G |-> FALSE], queuedAfterTerminal |-> FALSE,
  blockRejected |-> {}, blockAtReject |-> [g \in G |-> 0], consumed |-> {}, oldFinishedWithNewMap |-> FALSE,
  privateAtFence |-> FALSE]
Park1 ==
  /\ s.tasks = {} /\ s.lane = 3
  /\ s' = [s EXCEPT !.tasks = {1}, !.stage[1] = "waiting", !.current = 1,
      !.inbox = IF Mutation = "ConsumeEventEarly" THEN FALSE ELSE @]
ReleaseHolder(r) ==
  /\ r \in s.holders /\ 1 \in s.tasks
  /\ (r = "A" \/ Mode = "Single" \/ 2 \in s.tasks)
  /\ s' = [s EXCEPT !.holders = @ \ {r}, !.wake = TRUE]
CanAcquire(g) == Req(g) \notin s.holders /\ ~\E h \in s.held : Req(h) = Req(g)
Acquire(g) ==
  /\ g \in s.tasks /\ s.stage[g] = "waiting" /\ s.wake
  /\ (CanAcquire(g) \/ Mutation = "WakeIsGrant")
  /\ s' = [s EXCEPT !.stage[g] = "private", !.private = @ \cup {g},
      !.held = @ \cup {g}, !.granted = @ \cup {g}]
OuterCheck(g) ==
  /\ s.stage[g] = "private"
  /\ s' = [s EXCEPT !.stage[g] = IF s.terminal /\ Mutation # "DropOuterCheck" THEN "laneDone" ELSE "ready",
       !.outerSawTerminal[g] = s.terminal,
       !.outerRejected = @ \/ (s.terminal /\ Mutation # "DropOuterCheck")]
Enqueue(g) ==
  /\ s.stage[g] = "ready"
  /\ s' = IF s.tokenCancelled
       THEN [s EXCEPT !.stage[g] = "laneDone", !.tokenRejected = TRUE, !.tokenRejectAt = "enqueue"]
       ELSE [s EXCEPT !.stage[g] = "queued", !.queuedAfterTerminal = @ \/ s.terminal]
ExitBarrier ==
  /\ s.lane = 3 /\ 1 \in s.tasks /\ Mode # "Replacement"
  /\ s' = [s EXCEPT !.lane = 0]
FailBarrier ==
  /\ Mode = "Single" /\ s.lane = 3 /\ 1 \in s.tasks /\ ~s.operatorRequest
  /\ s' = [s EXCEPT !.lane = 0, !.terminal = TRUE, !.terminalReason = "failure", !.queuedBeforeFence = s.stage[1] = "queued",
                    !.privateAtFence = s.stage[1] = "private"]
OperatorRequest ==
  /\ Mode = "Single" /\ s.lane = 3 /\ s.stage[1] \in {"private","ready","queued"} /\ ~s.operatorRequest
  /\ s' = [s EXCEPT !.operatorRequest = TRUE, !.tokenCancelled = TRUE, !.queuedBeforeFence = s.stage[1] = "queued"]
PublishOperatorTerminal ==
  /\ s.operatorRequest /\ s.lane = 0 /\ s.stage[1] \in {"laneDone","done"}
  /\ s' = [s EXCEPT !.operatorRequest = FALSE, !.terminal = TRUE, !.terminalReason = "operator"]
Rollback ==
  /\ Mode = "Replacement" /\ s.lane = 3 /\ s.current = 1 /\ ~s.rolledBack
  /\ s' = [s EXCEPT !.current = 0, !.lane = 0, !.rolledBack = TRUE]
Reenter ==
  /\ Mode = "Replacement" /\ s.rolledBack /\ s.lane = 0 /\ 2 \notin s.tasks /\ ~s.terminal
  /\ s' = [s EXCEPT !.tasks = @ \cup {2}, !.stage[2] = "waiting", !.current = 2]
ParkNext ==
  /\ Mode = "Consecutive" /\ s.stage[1] = "returned" /\ s.lane = 1 /\ 2 \notin s.tasks
  /\ s' = [s EXCEPT !.tasks = @ \cup {2}, !.stage[2] = "waiting", !.current = 2]
Dequeue(g) ==
  /\ s.stage[g] = "queued" /\ s.lane = 0
  /\ s' = IF s.tokenCancelled
          THEN [s EXCEPT !.stage[g] = "laneDone", !.tokenRejected = TRUE, !.tokenRejectAt = "dequeue"]
          ELSE [s EXCEPT !.stage[g] = "checking", !.lane = g]
LaneTerminalCheck(g) ==
  /\ s.stage[g] = "checking" /\ s.lane = g
  /\ s' = IF s.terminal /\ Mutation \notin {"SkipLaneFence","SkipBothFences"}
          THEN [s EXCEPT !.stage[g] = "returned", !.terminalRejected = TRUE]
          ELSE [s EXCEPT !.stage[g] = "matched"]
CheckAndTransfer(g) ==
  /\ s.stage[g] = "matched" /\ s.lane = g
  /\ LET matches == s.current = g \/ (Mutation = "ValueEquality" /\ s.current # 0)
     IN s' = IF matches
        THEN [s EXCEPT !.map = g, !.private = @ \ {g}, !.stage[g] = "mapped",
           !.transferred = @ \cup {g}, !.blockAtTransfer[g] = s.current, !.current = 0,
           !.mapAfterTerminal = @ \/ s.terminal]
        ELSE [s EXCEPT !.stage[g] = "returned", !.blockRejected = @ \cup {g}, !.blockAtReject[g] = s.current]
Consume(g) ==
  /\ s.stage[g] = "mapped" /\ s.lane = g /\ s.map = g /\ g \in s.held
  /\ s' = IF s.terminal /\ Mutation # "SkipBothFences"
          THEN [s EXCEPT !.stage[g] = "returned"]
          ELSE [s EXCEPT !.map = 0, !.stage[g] = "body", !.bodyLive = @ \cup {g},
               !.bodyEver = @ \cup {g}, !.consumed = @ \cup {g},
               !.bodyResource[g] = Req(s.blockAtTransfer[g]), !.contextEvent[g] = s.inbox,
               !.inbox = FALSE, !.bodyAfterTerminal = @ \/ s.terminal]
FailMapped(g) ==
  /\ Mode = "Single" /\ s.stage[g] = "mapped" /\ s.lane = g
  /\ s' = [s EXCEPT !.stage[g] = "returned", !.resumeFailure = @ \cup {g}]
ReturnBody(g) ==
  /\ s.stage[g] = "body" /\ g \in s.bodyLive
  /\ s' = [s EXCEPT !.stage[g] = "returned", !.bodyLive = @ \ {g}, !.bodyDone = @ \cup {g},
      !.held = @ \ {g}, !.releases[g] = @ + 1]
FinishLane(g) ==
  /\ s.stage[g] = "returned" /\ s.lane = g
  /\ (Mode # "Consecutive" \/ g # 1 \/ 2 \in s.tasks)
  /\ LET unused == s.map = g
     IN s' = [s EXCEPT !.stage[g] = "laneDone", !.lane = 0,
         !.map = IF unused THEN 0 ELSE @,
         !.held = IF unused THEN @ \ {g} ELSE @,
         !.releases[g] = IF unused THEN @ + 1 ELSE @]
FinishProducer(g) ==
  /\ s.stage[g] = "laneDone"
  /\ LET ownPrivate == g \in s.private
         foreign == Mutation = "ForeignFinally" /\ s.map # 0 /\ s.map # g
         victim == s.map
     IN s' = [s EXCEPT !.stage[g] = "done", !.private = @ \ {g},
       !.oldFinishedWithNewMap = @ \/ (g = 1 /\ s.map = 2 /\ 2 \in s.held /\ s.stage[2] = "mapped"),
       !.held = (@ \ (IF foreign THEN {victim} ELSE {})) \ (IF ownPrivate /\ Mutation # "LeakPrivate" THEN {g} ELSE {}),
       !.releases[g] = IF ownPrivate /\ Mutation # "LeakPrivate" THEN @ + 1 ELSE @,
       !.releases[victim] = IF foreign THEN @ + 1 ELSE @,
       !.map = IF foreign THEN 0 ELSE @,
       !.terminal = @ \/ g \in s.resumeFailure,
       !.terminalReason = IF g \in s.resumeFailure /\ ~s.terminal THEN "failure" ELSE @]
CancelWaiting(g) ==
  /\ s.terminal /\ s.stage[g] = "waiting"
  /\ s' = [s EXCEPT !.stage[g] = "laneDone"]
Complete ==
  /\ ~s.terminal /\ s.lane = 0
  /\ LET last == IF Mode = "Single" THEN 1 ELSE 2
     IN last \in s.bodyDone /\ s.stage[last] \in {"laneDone","done"}
  /\ s' = [s EXCEPT !.terminal = TRUE, !.terminalReason = "success"]
CompleteOnLane ==
  /\ ~s.terminal
  /\ LET last == IF Mode = "Single" THEN 1 ELSE 2
     IN last \in s.bodyDone /\ s.stage[last] = "returned" /\ s.lane = last
  /\ s' = [s EXCEPT !.terminal = TRUE, !.terminalReason = "success"]
PublishReceipt ==
  /\ ~s.receipt /\ s.terminal /\ s.lane = 0 /\ s.private = {} /\ s.map = 0 /\ s.bodyLive = {}
  /\ s.held = {} /\ \A g \in s.tasks : s.stage[g] = "done"
  /\ s' = [s EXCEPT !.receipt = TRUE, !.holderAtReceipt = s.holders # {}]
PrematureReceipt ==
  /\ Mutation = "PrematureReceipt" /\ s.terminal /\ ~s.receipt
  /\ s' = [s EXCEPT !.receipt = TRUE]
Internal == ParkNext \/ PublishOperatorTerminal \/ PublishReceipt \/ CompleteOnLane
  \/ (\E g \in G : OuterCheck(g) \/ Enqueue(g) \/ Dequeue(g) \/ LaneTerminalCheck(g) \/ CheckAndTransfer(g) \/ Consume(g) \/ FinishLane(g) \/ FinishProducer(g))
External == Park1 \/ ExitBarrier \/ FailBarrier \/ OperatorRequest \/ Rollback \/ Reenter \/ Complete
  \/ (\E r \in R : ReleaseHolder(r))
  \/ (\E g \in G : Acquire(g) \/ ReturnBody(g) \/ FailMapped(g) \/ CancelWaiting(g))
Rest == /\ s.receipt /\ s.lane = 0 /\ s.private = {} /\ s.map = 0 /\ s.bodyLive = {} /\ s.held = {}
        /\ \A g \in s.tasks : s.stage[g] = "done"
        /\ UNCHANGED s
Next == Internal \/ External \/ Rest \/ PrematureReceipt
Spec == Init /\ [][Next]_vars
TypeAndReachability ==
  /\ s.tasks \subseteq G /\ s.current \in 0..2 /\ s.lane \in 0..3 /\ s.map \in 0..2
  /\ s.stage \in [G -> {"new","waiting","private","ready","queued","checking","matched","mapped","body","returned","laneDone","done"}]
  /\ s.holders \subseteq R /\ s.private \subseteq G /\ s.held \subseteq G /\ s.granted \subseteq G
  /\ s.transferred \subseteq G /\ s.blockAtTransfer \in [G -> 0..2]
  /\ s.blockAtReject \in [G -> 0..2] /\ s.outerSawTerminal \in [G -> BOOLEAN]
  /\ s.bodyLive \subseteq G /\ s.bodyEver \subseteq G /\ s.bodyDone \subseteq G
  /\ s.bodyResource \in [G -> R \cup {"none"}] /\ s.contextEvent \in [G -> BOOLEAN]
  /\ s.resumeFailure \subseteq G /\ s.blockRejected \subseteq G /\ s.consumed \subseteq G
  /\ s.releases \in [0..2 -> 0..2]
  /\ s.terminalReason \in {"none","failure","operator","success"}
  /\ s.tokenRejectAt \in {"none","enqueue","dequeue"}
  /\ \A b \in {s.wake,s.rolledBack,s.inbox,s.terminal,s.operatorRequest,s.tokenCancelled,s.mapAfterTerminal,
                s.bodyAfterTerminal,s.receipt,s.holderAtReceipt,s.queuedBeforeFence,s.tokenRejected,s.terminalRejected,
                s.outerRejected,s.queuedAfterTerminal,s.oldFinishedWithNewMap,s.privateAtFence} : b \in BOOLEAN
  /\ (C!NeedsInternal(s,Mode) => ENABLED <<Internal>>_s)
CapacityProtection == C!CapacityProtection(s)
GrantConservation == C!GrantConservation(s)
ExactAuthority == C!ExactAuthority(s)
MapLeaseRetained == C!MapLeaseRetained(s)
EventPreserved == C!EventPreserved(s,Mode)
TerminalFencing == C!TerminalFencing(s)
BusinessTerminalFence == ~s.bodyAfterTerminal
SettlementSound == C!SettlementSound(s)
NoWakeOnly == ~(s.wake /\ "A" \in s.holders /\ s.stage[1] = "waiting")
NoQueuedPrivate == ~(s.stage[1] = "queued" /\ s.lane = 3 /\ 1 \in s.private /\ 1 \in s.held)
NoLiveTransfer == ~(s.stage[1] = "mapped" /\ ~s.terminal /\ s.blockAtTransfer[1] = 1)
NoTerminalReject == ~(s.queuedBeforeFence /\ s.terminalRejected /\ s.stage[1] = "done" /\ s.releases[1] = 1)
NoTokenReject == ~(s.tokenRejectAt = "dequeue" /\ s.terminalReason = "operator" /\ s.stage[1] = "done" /\ s.releases[1] = 1)
NoPrequeueCancel == ~(s.tokenRejectAt = "enqueue" /\ s.terminalReason = "operator" /\ s.stage[1] = "done" /\ s.releases[1] = 1)
NoOuterPrivate == ~(s.privateAtFence /\ s.outerRejected /\ s.stage[1] = "done" /\ s.releases[1] = 1)
NoCheckQueueGap == ~(~s.outerSawTerminal[1] /\ s.queuedAfterTerminal /\ s.terminalRejected /\ s.stage[1] = "done")
NoDroppedOuter == ~(s.privateAtFence /\ s.outerSawTerminal[1] /\ s.queuedAfterTerminal /\ s.terminalRejected /\ s.stage[1] = "done")
NoReplacedReject == ~(Mode = "Replacement" /\ s.blockAtReject[1] = 2 /\ s.current = 2 /\ s.stage[1] = "done" /\ "B" \in s.holders)
NoMissingReject == ~(Mode = "Replacement" /\ 1 \in s.blockRejected /\ s.blockAtReject[1] = 0 /\ 2 \notin s.tasks /\ s.stage[1] = "done")
NoLaterMap == ~(Mode = "Consecutive" /\ s.oldFinishedWithNewMap /\ s.map = 2 /\ s.stage[1] = "done" /\ 2 \in s.held)
NoPayload == ~(1 \in s.bodyEver /\ s.contextEvent[1])
NoResumeFailure == ~(1 \in s.resumeFailure /\ s.stage[1] = "done" /\ s.releases[1] = 1 /\ s.terminalReason = "failure")
NoReceiptWithHolder == ~(s.receipt /\ s.holderAtReceipt)
=============================================================================
