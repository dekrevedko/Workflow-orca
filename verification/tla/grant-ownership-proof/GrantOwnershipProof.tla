-------------------------- MODULE GrantOwnershipProof --------------------------
EXTENDS Integers, Sequences, FiniteSets, TLC

CONSTANTS Layouts, Fault
VARIABLES layout, pc, d, a, b, o, r, callerW, change
vars == <<layout, pc, d, a, b, o, r, callerW, change>>

(* A finite causal experiment, not a refinement or an unbounded runtime model.
   Storage transitions update the independent oracle from their ACTUAL pre-state.
   Detached proposals/reports are separate values and can be stale or false. *)
X == [id |-> 17, pool |-> "X", units |-> 1, generation |-> 2]
Y == [id |-> 29, pool |-> "Y", units |-> 2, generation |-> 4]
Y2 == [id |-> 31, pool |-> "Y", units |-> 2, generation |-> 5]
Original == {X, Y}
Replaced == {X, Y2}
Proof(w, g, tickets, marked) == [w |-> w, g |-> g, tickets |-> tickets, marked |-> marked]
None == Proof(0, 0, {}, FALSE)
Fact(cut, w, g, tickets, marked, actor, committed) ==
    [cut |-> cut, partition |-> IF Fault = "DefaultPartition" /\ cut = "B2" THEN "default" ELSE "P",
     w |-> w, g |-> g, tickets |-> tickets, marked |-> marked, actor |-> actor, committed |-> committed]
Returned(proof, replay, authorized) == [proof |-> proof, replay |-> replay, authorized |-> authorized]
BlankAttempt == [valid |-> FALSE, w |-> 0, g |-> 0, tickets |-> {}, marked |-> FALSE, proof |-> None]
FreshLayouts == {"Direct", "Promoted"}
SeedLayouts == {"ConfirmRace", "Close", "ReplaceAfter", "ReplaceBefore", "Existing"}

Init ==
    /\ layout \in Layouts
    /\ pc = 0
    /\ change \in IF layout = "Existing" THEN {"WOnly", "GOnly"} ELSE {"None"}
    /\ callerW = 4
    /\ d = [w |-> IF layout \in FreshLayouts THEN 3 ELSE 6,
             g |-> CASE layout = "Existing" -> 9 [] layout = "ReplaceBefore" -> 9 [] OTHER -> 7 + (IF layout \in FreshLayouts THEN 0 ELSE 1),
             phase |-> IF layout \in FreshLayouts THEN "new" ELSE "held",
             live |-> CASE layout \in FreshLayouts -> {} [] layout = "ReplaceBefore" -> Replaced [] OTHER -> Original,
             journal |-> IF layout \in FreshLayouts THEN {} ELSE Original,
             marked |-> FALSE,
             origin |-> IF layout \in FreshLayouts THEN None ELSE Proof(4, 8, Original, FALSE),
             receipt |-> IF layout = "Existing" THEN Proof(6, 9, Original, FALSE) ELSE None]
    /\ a = BlankAttempt /\ b = BlankAttempt
    /\ o = [pendingW |-> IF layout \in FreshLayouts THEN 0 ELSE 4, sampledG |-> 7,
             grantW |-> IF layout \in FreshLayouts THEN 0 ELSE 4, grantG |-> IF layout \in FreshLayouts THEN 0 ELSE 8,
             activationW |-> IF layout \in FreshLayouts THEN 0 ELSE 6, activationActor |-> "seed",
             first |-> IF layout = "Existing" THEN Proof(6, 9, Original, FALSE) ELSE None,
             grantSnapshot |-> IF layout \in FreshLayouts THEN None ELSE Proof(4, 8, Original, FALSE),
             badReturn |-> FALSE, activeAtCommit |-> TRUE, exactAtCommit |-> TRUE, writes |-> IF layout = "Existing" THEN 1 ELSE 0]
    /\ r = [facts |-> <<>>, returns |-> <<>>, body |-> 0, grantConflict |-> FALSE,
             journalLoser |-> FALSE, activationLoser |-> FALSE, confirmConflict |-> FALSE, rejected |-> FALSE]

SampleG ==
    /\ layout \in FreshLayouts /\ pc = 0
    /\ o' = [o EXCEPT !.sampledG = d.g] /\ a' = [a EXCEPT !.g = d.g] /\ pc' = 22
    /\ UNCHANGED <<layout, d, b, r, callerW, change>>
BetweenSampleAndPending ==
    /\ layout \in FreshLayouts /\ pc = 22
    /\ d' = [d EXCEPT !.g = @ + 1] /\ pc' = 1
    /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
Pending ==
    /\ layout \in FreshLayouts /\ pc = 1
    /\ d' = [d EXCEPT !.w = @ + 1, !.phase = "pending"]
    /\ o' = [o EXCEPT !.pendingW = d.w + 1]
    /\ r' = [r EXCEPT !.facts = Append(@, Fact("B1", d.w + 1, a.g, {}, FALSE, "A", TRUE))]
    /\ pc' = 2 /\ UNCHANGED <<layout, a, b, callerW, change>>
OwnerProgress ==
    /\ layout \in FreshLayouts /\ pc = 2
    /\ d' = IF layout = "Promoted" THEN [d EXCEPT !.w = @ + 1] ELSE d
    /\ pc' = 3 /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
ReadGrant ==
    /\ layout \in FreshLayouts /\ pc \in {3, 6}
    /\ a' = [valid |-> TRUE, w |-> d.w, g |-> d.g, tickets |-> Original, marked |-> FALSE, proof |-> None]
    /\ pc' = IF pc = 3 THEN 4 ELSE 5
    /\ UNCHANGED <<layout, d, b, o, r, callerW, change>>
GrantRival ==
    /\ layout \in FreshLayouts /\ pc = 4
    /\ d' = IF layout = "Promoted" THEN [d EXCEPT !.g = @ + 1] ELSE d
    /\ pc' = 5 /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
TryGrant ==
    /\ layout \in FreshLayouts /\ pc = 5
    /\ IF a.g = d.g /\ a.w = d.w
       THEN /\ d' = [d EXCEPT !.g = @ + 1, !.live = Original, !.origin = Proof(a.w, d.g + 1, Original, FALSE)]
            /\ o' = [o EXCEPT !.grantW = d.w, !.grantG = d.g + 1,
                 !.grantSnapshot = Proof(d.w, d.g + 1, Original, FALSE)]
            /\ a' = [a EXCEPT !.proof = Proof(a.w, d.g + 1, Original, FALSE)]
            /\ r' = IF layout = "Promoted" THEN [r EXCEPT !.facts = Append(@,
                 Fact("B2", a.w, d.g + 1, Original, FALSE, "promoter", TRUE))] ELSE r
            /\ pc' = 7
       ELSE /\ d' = d /\ o' = o /\ a' = a /\ pc' = 6
            /\ r' = [r EXCEPT !.grantConflict = TRUE,
                !.facts = IF Fault = "ReportLostGrant" THEN Append(@, Fact("B2", a.w, a.g + 1, Original, FALSE, "A", TRUE)) ELSE @]
    /\ UNCHANGED <<layout, b, callerW, change>>
MarkAfterGrant ==
    /\ layout \in FreshLayouts /\ pc = 7
    /\ d' = IF layout = "Promoted" THEN [d EXCEPT !.g = @ + 1, !.marked = TRUE] ELSE d
    /\ pc' = 8 /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
ReportGrant ==
    /\ layout \in FreshLayouts /\ pc = 8
    /\ LET local == IF layout = "Direct" THEN a.proof ELSE d.origin
           w == IF Fault = "CallerWorkflow" THEN callerW ELSE local.w
           g == CASE Fault = "GenerationVersion" -> 4 [] Fault = "LatestGovernance" -> d.g [] OTHER -> local.g
       IN r' = [r EXCEPT !.facts = Append(@, Fact("B2", w, g, local.tickets, local.marked,
                    IF layout = "Direct" THEN "direct-return" ELSE "cold-adopter", TRUE))]
    /\ pc' = 9 /\ UNCHANGED <<layout, d, a, b, o, callerW, change>>
ReadJournal ==
    /\ layout \in FreshLayouts /\ pc = 9
    /\ a' = [a EXCEPT !.w = d.w] /\ b' = [a EXCEPT !.w = d.w]
    /\ pc' = 10 /\ UNCHANGED <<layout, d, o, r, callerW, change>>
JournalWinner ==
    /\ layout \in FreshLayouts /\ pc = 10 /\ a.w = d.w
    /\ d' = [d EXCEPT !.w = @ + 1, !.phase = "journalled", !.journal = Original]
    /\ pc' = 11 /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
JournalLoser ==
    /\ layout \in FreshLayouts /\ pc = 11
    /\ r' = [r EXCEPT !.journalLoser = layout = "Promoted" /\ b.w # d.w]
    /\ pc' = 12 /\ UNCHANGED <<layout, d, a, b, o, callerW, change>>
ReadActivation ==
    /\ layout \in FreshLayouts /\ pc = 12
    /\ a' = [a EXCEPT !.w = d.w] /\ b' = [b EXCEPT !.w = d.w]
    /\ pc' = 13 /\ UNCHANGED <<layout, d, o, r, callerW, change>>
ActivateWinner ==
    /\ layout \in FreshLayouts /\ pc = 13 /\ a.w = d.w
    /\ d' = [d EXCEPT !.w = @ + 1, !.phase = "held"]
    /\ o' = [o EXCEPT !.activationW = d.w + 1, !.activationActor = "A"]
    /\ r' = [r EXCEPT !.facts = Append(@, Fact("B3", d.w + 1, d.origin.g, Original, d.origin.marked, "A", TRUE))]
    /\ pc' = 14 /\ UNCHANGED <<layout, a, b, callerW, change>>
ActivateLoser ==
    /\ layout \in FreshLayouts /\ pc = 14
    /\ r' = [r EXCEPT !.activationLoser = layout = "Promoted" /\ b.w # d.w,
        !.facts = IF layout = "Promoted" /\ Fault = "ReportLostActivation"
            THEN Append(@, Fact("B3", d.w, d.origin.g, Original, d.origin.marked, "B", FALSE)) ELSE @]
    /\ pc' = 15 /\ UNCHANGED <<layout, d, a, b, o, callerW, change>>

ReadConfirmation ==
    /\ ((layout \in FreshLayouts /\ pc = 15) \/ (layout \in SeedLayouts /\ pc = 0))
    /\ a' = [valid |-> d.phase = "held" /\ (d.live = d.journal \/
                    (Fault = "FirstTicketOnly" /\ X \in d.live /\ X \in d.journal)) /\
                    (layout # "Existing" \/ (d.receipt.g > 0 /\ d.receipt.tickets = d.journal)),
             w |-> d.w, g |-> d.g, tickets |-> d.journal, marked |-> d.marked, proof |-> d.receipt]
    /\ r' = IF layout \in FreshLayouts /\ Fault = "BodyWithoutConfirmation" THEN [r EXCEPT !.body = @ + 1] ELSE r
    /\ pc' = IF layout \in FreshLayouts THEN 16 ELSE 1
    /\ UNCHANGED <<layout, d, b, o, callerW, change>>
Interfere ==
    /\ layout \in SeedLayouts /\ pc = 1
    /\ b' = a
    /\ d' = CASE layout = "Close" -> [d EXCEPT !.w = @ + 1, !.phase = "closed"]
             [] layout = "ReplaceAfter" -> [d EXCEPT !.g = @ + 1, !.live = Replaced]
             [] layout = "Existing" -> IF change = "WOnly" THEN [d EXCEPT !.w = @ + 1, !.phase = "closed"]
                                      ELSE [d EXCEPT !.g = @ + 1, !.live = Replaced]
             [] OTHER -> d
    /\ pc' = 2 /\ UNCHANGED <<layout, a, o, r, callerW, change>>
FreshAllowed(attempt) == attempt.valid /\ (attempt.w = d.w \/ Fault = "OmitWorkflowFence") /\
    (attempt.g = d.g \/ Fault = "OmitGovernanceFence")
FreshConfirmation(actor) ==
    /\ (actor = "A" /\ ((layout \in FreshLayouts /\ pc = 16) \/
         (layout \in SeedLayouts \ {"Existing"} /\ pc = 2))) \/
        (actor = "B" /\ layout = "ConfirmRace" /\ pc = 3)
    /\ LET attempt == IF actor = "A" THEN a ELSE b
           accepted == FreshAllowed(attempt)
           proof == Proof(attempt.w, d.g + 1, attempt.tickets, attempt.marked)
       IN IF accepted
          THEN /\ d' = [d EXCEPT !.g = @ + 1, !.receipt = proof]
               /\ o' = [o EXCEPT !.first = IF o.writes = 0 THEN Proof(d.w, d.g + 1, d.live, d.marked) ELSE @,
                    !.writes = @ + 1, !.activeAtCommit = d.phase = "held" /\ d.w = attempt.w,
                    !.exactAtCommit = d.live = attempt.tickets /\ d.journal = attempt.tickets,
                    !.badReturn = @ \/ ~(d.phase = "held" /\ d.w = attempt.w /\ d.live = attempt.tickets)]
               /\ r' = [r EXCEPT !.facts = Append(@, Fact("B4", proof.w, proof.g, proof.tickets, proof.marked, actor, TRUE)),
                    !.returns = Append(@, Returned(proof, FALSE, TRUE))]
          ELSE /\ d' = d /\ o' = o
               /\ r' = [r EXCEPT !.rejected = TRUE,
                    !.confirmConflict = @ \/ (actor = "B" /\ attempt.valid /\ (attempt.w # d.w \/ attempt.g # d.g))]
    /\ pc' = IF actor = "B" THEN 4 ELSE IF layout \in FreshLayouts THEN 17 ELSE 3
    /\ UNCHANGED <<layout, a, b, callerW, change>>
BenignDrift ==
    /\ layout \in FreshLayouts /\ pc = 17
    /\ d' = [d EXCEPT !.w = @ + 1, !.g = @ + 1, !.marked = TRUE]
    /\ pc' = 18 /\ UNCHANGED <<layout, a, b, o, r, callerW, change>>
ReadExisting ==
    /\ (layout \in FreshLayouts /\ pc = 18) \/ (layout = "ConfirmRace" /\ pc = 4)
    /\ b' = [valid |-> d.phase = "held" /\ d.live = d.journal /\ d.receipt.g > 0 /\ d.receipt.tickets = d.live,
             w |-> d.w, g |-> d.g, tickets |-> d.journal, marked |-> d.marked, proof |-> d.receipt]
    /\ pc' = IF layout = "ConfirmRace" THEN 5 ELSE 21
    /\ UNCHANGED <<layout, d, a, o, r, callerW, change>>
ExistingAllowed == b.valid /\ b.w = d.w /\ b.g = d.g
(* Independent durable/history oracle at the overlapping G2/W2 validation cut.
   It does not trust b.valid or reuse the application acceptance checker. *)
ActualReplayOwnership == d.phase = "held" /\ d.live = o.grantSnapshot.tickets /\
    d.journal = o.grantSnapshot.tickets /\ d.receipt = o.first /\ b.proof = o.first /\
    b.tickets = d.journal /\ b.w = d.w /\ b.g = d.g
ValidateExisting ==
    /\ (layout \in FreshLayouts /\ pc = 21) \/ (layout = "ConfirmRace" /\ pc = 5) \/ (layout = "Existing" /\ pc = 2)
    /\ LET accepted == ExistingAllowed \/ (Fault = "TrustOldReceipt" /\ d.receipt.g > 0)
           returned == IF Fault = "RewriteReplay" THEN Proof(d.w, d.g, d.live, d.marked) ELSE b.proof
       IN /\ r' = IF accepted THEN [r EXCEPT !.returns = Append(@, Returned(returned, TRUE, TRUE))]
                    ELSE [r EXCEPT !.rejected = TRUE]
          /\ o' = [o EXCEPT !.badReturn = @ \/ (accepted /\ ~ActualReplayOwnership),
                     !.writes = IF accepted /\ Fault = "AppendReplay" THEN @ + 1 ELSE @]
          /\ d' = IF accepted /\ Fault = "AppendReplay" THEN [d EXCEPT !.g = @ + 1] ELSE d
    /\ pc' = CASE layout = "ConfirmRace" -> 6 [] layout = "Existing" -> 3 [] OTHER -> 19
    /\ UNCHANGED <<layout, a, b, callerW, change>>
Body ==
    /\ layout \in FreshLayouts /\ pc = 19 /\ d.phase = "held" /\ d.receipt.g > 0
    /\ r' = [r EXCEPT !.body = @ + 1] /\ pc' = 20
    /\ UNCHANGED <<layout, d, a, b, o, callerW, change>>
Next == SampleG \/ BetweenSampleAndPending \/ Pending \/ OwnerProgress \/ ReadGrant \/ GrantRival \/ TryGrant \/ MarkAfterGrant \/ ReportGrant \/
        ReadJournal \/ JournalWinner \/ JournalLoser \/ ReadActivation \/ ActivateWinner \/ ActivateLoser \/
        ReadConfirmation \/ Interfere \/ (\E actor \in {"A", "B"} : FreshConfirmation(actor)) \/ BenignDrift \/ ReadExisting \/ ValidateExisting \/ Body
Spec == Init /\ [][Next]_vars

FactValues == {r.facts[i] : i \in 1..Len(r.facts)}
ReturnValues == {r.returns[i] : i \in 1..Len(r.returns)}
TypeOK == /\ layout \in FreshLayouts \cup SeedLayouts /\ pc \in 0..22
          /\ d.w \in 3..12 /\ d.g \in 7..17 /\ o.writes \in 0..2
          /\ d.live \in SUBSET (Original \cup {Y2}) /\ Len(r.facts) <= 7 /\ Len(r.returns) <= 2 /\ r.body \in 0..2
FactPartition == \A f \in FactValues : f.partition = "P"
ReservationCommittedBeforeReport == \A f \in FactValues : f.cut = "B2" => o.grantG > 0
ReservationGCut == \A f \in FactValues : (f.cut = "B2" /\ o.grantG > 0) => f.g = o.grantG
ReservationWCut == \A f \in FactValues : (f.cut = "B2" /\ o.grantG > 0) => f.w = o.grantW
ActivationWinnerOnly == \A f \in FactValues : f.cut = "B3" =>
    (o.activationW > 0 /\ f.w = o.activationW /\ f.actor = o.activationActor)
ConfirmedActiveAtCommit == o.first.g = 0 \/ o.activeAtCommit
ConfirmedTicketsAtCommit == o.first.g = 0 \/ o.exactAtCommit
BodyHasCausalConfirmation == r.body = 0 \/ o.first.g > 0
ReplayMatchesFirst == \A v \in ReturnValues : v.replay => v.proof = o.first
AtMostOneConfirmationWrite == o.writes <= 1
ReturnedOnlyAfterCurrentValidation == ~o.badReturn
CausalFacts == \A f \in FactValues :
    CASE f.cut = "B1" -> f.w = o.pendingW /\ f.g = o.sampledG /\ f.tickets = {} /\ ~f.marked
      [] f.cut = "B2" -> f.w = o.grantSnapshot.w /\ f.g = o.grantSnapshot.g /\
            f.tickets = o.grantSnapshot.tickets /\ f.marked = o.grantSnapshot.marked
      [] f.cut = "B3" -> f.w = o.activationW /\ f.g = o.grantSnapshot.g /\
            f.tickets = o.grantSnapshot.tickets /\ f.marked = o.grantSnapshot.marked
      [] f.cut = "B4" -> f.w = o.first.w /\ f.g = o.first.g /\ f.tickets = o.first.tickets /\ f.marked = o.first.marked
      [] OTHER -> FALSE
NoDirectCutWitness == ~(layout = "Direct" /\ pc = 17 /\ Len(r.facts) = 4 /\ <<r.facts[1].cut, r.facts[2].cut, r.facts[3].cut, r.facts[4].cut>> = <<"B1", "B2", "B3", "B4">> /\ CausalFacts /\ r.body = 0 /\ o.writes = 1)
NoPromotedClaimantsWitness == ~(layout = "Promoted" /\ pc = 20 /\ r.grantConflict /\ r.journalLoser /\ r.activationLoser /\
    o.grantW # callerW /\ d.g # o.grantG /\ d.marked /\ o.writes = 1 /\ Len(r.returns) = 2 /\
    Len(r.facts) = 5 /\ r.facts[2].actor = "promoter" /\ r.facts[3].actor = "cold-adopter" /\
    r.facts[2] = [r.facts[3] EXCEPT !.actor = "promoter"] /\ r.returns[2].proof = o.first)
NoConcurrentConfirmationWitness == ~(layout = "ConfirmRace" /\ pc = 6 /\ o.writes = 1 /\ d.g = 9 /\
    r.confirmConflict /\ Len(r.returns) = 2 /\ r.returns[1].proof = r.returns[2].proof /\ Len(r.facts) = 1)
NoWorkflowClosureWitness == ~(layout = "Close" /\ pc = 3 /\ r.rejected /\ o.writes = 0 /\ d.g = 8 /\ r.body = 0)
NoSecondTicketReplacementWitness == ~(layout = "ReplaceAfter" /\ pc = 3 /\ r.rejected /\ o.writes = 0 /\ d.live = Replaced /\ r.body = 0)
NoInvalidReplayWitness == ~(layout = "Existing" /\ pc = 3 /\ r.rejected /\ o.writes = 1 /\ Len(r.returns) = 0 /\ r.body = 0)
=============================================================================
