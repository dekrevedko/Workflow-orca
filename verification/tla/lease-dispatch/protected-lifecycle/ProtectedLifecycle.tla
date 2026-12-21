----------------------- MODULE ProtectedLifecycle -----------------------
EXTENDS Naturals, FiniteSets

CONSTANT Fault
VARIABLE s
vars == <<s>>

\* One activated occurrence, two pools, one eligible FIFO successor.
Original == {"X1.g2", "Y2.g1"}
Successor == {"X1.g3", "Y2.g2"}
Receipt(purpose, group) ==
    [intent |-> "exit-1", token |-> "A", tickets |-> group, kind |-> purpose]
Dispatch(worker, ordinal) ==
    [op |-> "posting", token |-> "A", worker |-> worker, ordinal |-> ordinal,
     deadline |-> IF ordinal = 1 THEN 30 ELSE 60]

Init ==
    \E mode \in {"Predicate", "Success", "Rollback", "Bare", "Escaped", "Timeout"} :
        s = [mode |-> mode, owner |-> "A", cut |-> "None", wake |-> TRUE,
             phase |-> "Ready", ordinal |-> 1, timer |-> "None",
             last |-> "None", localAck |-> FALSE, elected |-> {}, retryProof |-> {},
             failed |-> {}, attested |-> {},
             issued |-> {}, entered |-> {}, returned |-> {}, dead |-> {},
             jobs |-> {}, uncertain |-> FALSE, intent |-> "None",
             detached |-> FALSE, stopProof |-> FALSE,
             held |-> Original, promoted |-> {}, receipt |-> {}]

Visible == s.phase \in {"Published", "Done"}
Outstanding == s.issued \ (s.returned \cup s.dead)
Current == Dispatch(s.last, s.ordinal)

\* Losing a grant erases local knowledge only. An old authorized invocation
\* can still enter or report return. Adoption fences A even at unchanged W.
LoseOwner ==
    /\ s.owner = "A" /\ s.phase # "Done"
    /\ s' = [s EXCEPT !.owner = "None", !.localAck = FALSE,
             !.cut = IF s.receipt # {} THEN "AfterRelease" ELSE s.phase]

Recover ==
    /\ s.owner = "None" /\ s.wake
    /\ s' = [s EXCEPT !.owner = "B"]

\* Ready and committed Retry exclude entry for the pending ordinal. InFlight
\* does not, even if the actual entry trace is empty. A fresh dispatch after
\* loss must preserve that ambiguity and the same logical coordinate.
Admit ==
    /\ s.mode # "Predicate"
    /\ \/ s.phase = "Ready"
       \/ s.phase = "Retry" /\ s.timer \in {"Immediate", "Due"}
       \/ s.phase = "InFlight" /\ s.last # s.owner
    /\ Outstanding = {} \/ Fault = "SkipExclusion"
    /\ LET replay == s.phase = "InFlight" /\
                     ~(Fault = "InferNonEntry" /\ Current \notin s.entered)
           localOnly == Fault = "LocalOnly" /\ s.phase = "Retry" /\ ~s.localAck
       IN s' = [s EXCEPT !.phase = "InFlight", !.last = s.owner,
                !.issued = @ \cup {Dispatch(s.owner, s.ordinal)},
                !.uncertain = @ \/ replay \/ localOnly]

Enter(d) ==
    /\ d \notin s.entered
    /\ s' = [s EXCEPT !.entered = @ \cup {d},
             !.jobs = IF d.ordinal = 1 /\ s.mode \in {"Escaped", "Timeout"}
                      THEN @ \cup {d} ELSE @]

\* The adapter returns the same error on all three failure channels. Only
\* the verified boundary contributes an immutable, dispatch-specific proof.
Return(d) ==
    /\ d \in s.entered
    /\ s' = [s EXCEPT !.returned = @ \cup {d},
             !.failed = IF d.ordinal = 1 /\ s.mode \in {"Rollback", "Bare", "Escaped"}
                        THEN @ \cup {d} ELSE @,
             !.attested = IF d.ordinal = 1 /\ s.mode = "Rollback"
                          THEN @ \cup {d} ELSE @]

\* Physical return or proven process death excludes that body alone.
\* Neither action removes an external job or elects a business result.
Physical ==
    \E d \in Outstanding :
        \/ Enter(d)
        \/ Return(d)
        \/ d.worker # s.owner /\ s' = [s EXCEPT !.dead = @ \cup {d}]

StopJob ==
    \E d \in s.jobs : s' = [s EXCEPT !.jobs = @ \ {d}]

\* One policy election commits the proof, ordinal and eligibility together.
\* A timeout may elect while a body still runs. The next admission must wait.
ElectRetry ==
    /\ s.phase = "InFlight" /\ s.last = s.owner /\ s.ordinal = 1
    /\ Current \in s.failed \/ (s.mode = "Timeout" /\ Current \in s.entered)
    /\ \E delay \in {"Immediate", "Waiting"} :
        LET foreign == s.attested \ {Current}
            proof == IF Fault = "WrongBinding" /\ foreign # {} THEN foreign
                     ELSE s.attested \cap {Current}
            clean == proof # {} \/ (Fault = "TrustBare" /\ Current \in s.failed)
        IN s' = [s EXCEPT !.ordinal = 2, !.phase = "Retry", !.timer = delay,
                 !.localAck = TRUE, !.uncertain = @ \/ ~clean,
                 !.elected = {Current}, !.retryProof = proof]

TimerDue ==
    /\ s.timer = "Waiting"
    /\ s' = [s EXCEPT !.timer = "Due"]

\* Workflow decision W1. No dispatch exists for a first predicate failure.
CommitIntent ==
    /\ \/ s.phase = "Ready" /\ s.mode = "Predicate"
       \/ /\ s.phase = "InFlight" /\ s.last = s.owner
          /\ Current \in s.returned /\ (s.mode = "Success" \/ s.ordinal = 2)
    /\ s' = [s EXCEPT !.phase = "Intent", !.wake = Fault # "DropWake",
             !.intent = IF s.uncertain THEN "Detach" ELSE "Ordinary"]

Detach ==
    /\ s.phase = "Intent" /\ s.intent = "Detach" /\ ~s.detached
    /\ s' = [s EXCEPT !.detached = TRUE]

\* The trusted caller can prove stop or causal absence only after every
\* possible submitter and independent job is gone. Governance sees the call.
AttestStop ==
    /\ s.detached /\ ~s.stopProof
    /\ (Outstanding = {} /\ s.jobs = {}) \/ (Fault = "ReturnAsStop" /\ s.returned # {})
    /\ s' = [s EXCEPT !.stopProof = TRUE]

\* Governance G atomically writes the exact receipt and promotes the FIFO
\* waiter. Workflow publication and confirmed-release repair are separate.
Transfer(purpose) ==
    /\ s.held = Original /\ s.receipt = {}
    /\ LET released == IF Fault = "PartialRelease" THEN {"X1.g2"} ELSE Original
       IN s' = [s EXCEPT !.held = @ \ released, !.promoted = Successor,
                !.receipt = {Receipt(purpose, released)}]

OrdinaryClose ==
    /\ s.phase = "Intent" /\ s.intent = "Ordinary"
    /\ Transfer("Ordinary")

Confirm ==
    /\ s.detached /\ s.stopProof
    /\ Transfer("Confirmed")

\* W2 may consume only its own exact ordinary receipt or committed detachment.
Publish ==
    /\ s.phase = "Intent"
    /\ s.detached \/ s.receipt = {Receipt("Ordinary", Original)} \/ Fault = "EarlyPublish"
    /\ s' = [s EXCEPT !.phase = IF s.detached THEN "Published" ELSE "Done",
             !.wake = s.detached]

FinishConfirmation ==
    /\ s.phase = "Published" /\ s.receipt = {Receipt("Confirmed", Original)}
    /\ s' = [s EXCEPT !.phase = "Done", !.wake = FALSE]

OwnerTurn ==
    /\ s.owner # "None"
    /\ (Admit \/ ElectRetry \/ CommitIntent \/ Detach \/ OrdinaryClose
        \/ Publish \/ FinishConfirmation)

Next == LoseOwner \/ Recover \/ Physical \/ StopJob \/ OwnerTurn \/ TimerDue
        \/ AttestStop \/ Confirm \/ (s.phase = "Done" /\ UNCHANGED vars)
Spec == Init /\ [][Next]_vars

\* No fairness in safety. Only the stronger assumption forces remote work
\* to end. At most one loss, two policy ordinals and three dispatches.
FairService == Spec /\ WF_vars(Recover) /\ WF_vars(Physical) /\ WF_vars(TimerDue)
                    /\ WF_vars(OwnerTurn) /\ WF_vars(AttestStop) /\ WF_vars(Confirm)
FairStop == FairService /\ WF_vars(StopJob)

\* Check the history independently of the elected flags and fault selector.
Replayed == \E i \in 1..2 : {Dispatch("A", i), Dispatch("B", i)} \subseteq s.issued
MustDetach == Replayed \/ s.mode \in {"Bare", "Escaped", "Timeout"}
ConsistentDecision ==
    s.intent # "None" => (s.intent = "Detach") = MustDetach
RetryEvidence ==
    /\ (s.ordinal = 2) = (s.elected # {})
    /\ s.retryProof # {} => s.retryProof = s.elected /\ s.retryProof \subseteq s.attested
    /\ s.elected # {} /\ s.retryProof = {} => s.uncertain
    /\ s.mode = "Predicate" => s.issued = {}
PhysicalExclusion == Cardinality(Outstanding) <= 1
Recoverable == s.owner = "None" /\ s.phase # "Done" => s.wake
NoSplit ==
    \/ s.held = Original /\ s.promoted = {} /\ s.receipt = {}
    \/ s.held = {} /\ s.promoted = Successor /\
       s.receipt = {Receipt(IF s.detached THEN "Confirmed" ELSE "Ordinary", Original)}
NoUnsafeReuse == s.promoted # {} => s.jobs = {} /\ Outstanding = {}
PublicationOrder ==
    Visible => IF MustDetach THEN s.detached
               ELSE s.receipt = {Receipt("Ordinary", Original)}
FinalReceipt == s.phase = "Done" => s.promoted = Successor

EventuallyVisible == <>Visible
CleanOrConfirmedProgress == (s.intent = "Ordinary" \/ s.stopProof) ~> (s.phase = "Done")
EventualDrain == <>(s.phase = "Done")

\* Inverted reachability predicates produce traces in unfaulted profiles.
NoCleanHandoff == ~(s.cut = "Retry" /\ s.timer = "Due" /\ s.mode = "Rollback"
                    /\ Visible /\ ~s.detached /\ Dispatch("B", 2) \in s.entered)
NoLiveJobAtPublication == ~(s.cut = "Retry" /\ s.mode = "Escaped" /\ Visible
                            /\ s.jobs # {} /\ s.held = Original)
NoJobAfterDeath == ~(s.cut = "InFlight" /\ s.mode = "Escaped" /\ Visible /\
                     Dispatch("A", 1) \in s.dead \cap s.jobs /\ s.detached)
NoNonEntry == ~(s.cut = "Ready" /\ s.mode = "Success" /\ Visible /\ ~s.detached)
NoLossBeforeEntry == ~(s.cut = "InFlight" /\ s.mode = "Success" /\ Visible /\
                       Dispatch("A", 1) \notin s.entered /\ Dispatch("B", 1) \in s.entered)
NoPromotedRecovery == ~(s.cut = "AfterRelease" /\ s.mode = "Predicate" /\
                         Visible /\ s.promoted = Successor)
=============================================================================
