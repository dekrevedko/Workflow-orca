--------------------------- MODULE ResourcePoolResize ---------------------------
EXTENDS Naturals, Sequences

CONSTANT Fault
VARIABLES layout, target, pool, version, phase, proposal, retried, released,
          cancelled, history
vars == <<layout, target, pool, version, phase, proposal, retried, released,
          cancelled, history>>

Members(s) == {s[i] : i \in 1..Len(s)}
Open == "close" \notin Members(history)
Units(w, p) ==
    CASE w = "first"  -> IF p = "X" THEN 2 ELSE 0
      [] w = "holder" -> IF p = "X" THEN 2 ELSE 0
      [] OTHER        -> IF p = (IF layout = "loaded" THEN "X" ELSE "Y") THEN 1 ELSE 0

RECURSIVE Used(_, _)
Used(tickets, p) ==
    IF tickets = <<>> THEN 0 ELSE Units(Head(tickets), p) + Used(Tail(tickets), p)

EmptyProposal == [write |-> [grants |-> <<>>, after |-> [capacity |-> 0, queue |-> <<>>, tickets |-> <<>>]],
                  version |-> 0, open |-> FALSE]

Init ==
    /\ layout \in {"disjoint", "loaded"}
    /\ target \in IF layout = "disjoint" THEN {2} ELSE {3, 4, 5}
    /\ pool = [capacity |-> IF layout = "disjoint" THEN 1 ELSE 2,
               queue |-> <<"first", "second">>,
               tickets |-> IF layout = "disjoint" THEN <<>> ELSE <<"holder">>]
    /\ version = 0 /\ phase = "pending" /\ proposal = EmptyProposal /\ retried = {}
    /\ released = FALSE /\ cancelled = FALSE /\ history = <<>>

\* Selected tickets are computed against a detached read. Pool Y always has one unit.
RECURSIVE SelectGrants(_, _, _, _)
SelectGrants(q, x, y, open) ==
    IF q = <<>> THEN <<>>
    ELSE LET w == Head(q) IN
        IF w = "first" /\ ~open THEN SelectGrants(Tail(q), x, y, open)
        ELSE IF Units(w, "X") <= x /\ Units(w, "Y") <= y
             THEN <<w>> \o SelectGrants(Tail(q), x - Units(w, "X"), y - Units(w, "Y"), open)
             ELSE IF Fault = "bypass" THEN SelectGrants(Tail(q), x, y, open) ELSE <<>>

Plan(g, open, drain) ==
    LET grants == IF drain THEN SelectGrants(g.queue, g.capacity - Used(g.tickets, "X"),
                                               1 - Used(g.tickets, "Y"), open)
                  ELSE <<>>
    IN [grants |-> grants,
        after |-> [g EXCEPT !.tickets = @ \o grants,
                            !.queue = SelectSeq(@, LAMBDA w : w \notin Members(grants))]]

ReadResize ==
    /\ phase = "pending"
    /\ proposal' = [write |-> Plan([pool EXCEPT !.capacity = target], Open, Fault # "noDrain"),
                    version |-> version, open |-> Open]
    /\ phase' = "prepared"
    /\ UNCHANGED <<layout, target, pool, version, retried, released, cancelled, history>>

\* Only promotion of the scoped first waiter requires its workflow checkpoint guard.
Conflicts ==
    {reason \in {"governance", "owner"} :
        IF reason = "governance" THEN proposal.version # version /\ Fault # "noVersion"
        ELSE proposal.open # Open /\ "first" \in Members(proposal.write.grants)
             /\ Fault # "noOwner"}

FinishResize ==
    /\ phase = "prepared"
    /\ IF Conflicts # {}
       THEN /\ phase' = "pending" /\ retried' = retried \cup Conflicts
            /\ UNCHANGED <<pool, version, history>>
       ELSE /\ phase' = "done" /\ pool' = proposal.write.after
            /\ version' = version + 1 /\ history' = history \o proposal.write.grants
            /\ UNCHANGED retried
    /\ proposal' = EmptyProposal
    /\ UNCHANGED <<layout, target, released, cancelled>>

CloseOwner ==
    /\ Open /\ history' = Append(history, "close")
    /\ UNCHANGED <<layout, target, pool, version, phase, proposal, retried, released, cancelled>>

RemoveAndDrain(w) ==
    LET freed == [pool EXCEPT !.tickets = SelectSeq(@, LAMBDA t : t # w),
                              !.queue = SelectSeq(@, LAMBDA t : t # w)]
        write == Plan(freed, Open, TRUE)
    IN /\ pool' = write.after /\ history' = history \o write.grants /\ version' = version + 1

ReleaseHolder ==
    /\ "holder" \in Members(pool.tickets) /\ ~released
    /\ released' = TRUE /\ RemoveAndDrain("holder")
    /\ UNCHANGED <<layout, target, phase, proposal, retried, cancelled>>

CancelFirst ==
    /\ ~Open /\ ~cancelled /\ cancelled' = TRUE /\ RemoveAndDrain("first")
    /\ UNCHANGED <<layout, target, phase, proposal, retried, released>>

ResizeStep == ReadResize \/ FinishResize
Next == ResizeStep \/ CloseOwner \/ CancelFirst \/ ReleaseHolder
FairSteps == [][Next]_vars /\ WF_vars(ResizeStep) /\ WF_vars(CancelFirst)
Spec == Init /\ FairSteps
DisjointSpec == Init /\ layout = "disjoint" /\ FairSteps

\* These properties inspect committed history, reservations and the live queue.
AtMostOnce == \A i,j \in 1..Len(history) : i # j => history[i] # history[j]
NoBypass == \A i \in 1..Len(history) : history[i] = "second" =>
    \E j \in 1..(i-1) : history[j] \in {"first", "close"}
NoClosedGrant == \A i,j \in 1..Len(history) :
    history[i] = "close" /\ history[j] = "first" => j < i
Reservations ==
    /\ Used(pool.tickets, "X") <= pool.capacity /\ Used(pool.tickets, "Y") <= 1
    /\ Members(pool.queue) \intersect Members(pool.tickets) = {}
    /\ \A i,j \in 1..Len(pool.tickets) : i # j => pool.tickets[i] # pool.tickets[j]
NoResurrection ==
    /\ released => "holder" \notin Members(pool.tickets)
    /\ cancelled => "first" \notin (Members(pool.tickets) \cup Members(pool.queue))

EligibleHead ==
    LET live == SelectSeq(pool.queue, LAMBDA w : w # "first" \/ Open)
    IN IF live = <<>> THEN FALSE
       ELSE \A p \in {"X","Y"} : Used(pool.tickets, p) + Units(Head(live), p)
                                  <= (IF p = "X" THEN pool.capacity ELSE 1)
DrainedOnResize == phase = "done" /\ (Open \/ cancelled) => ~EligibleHead
ResizeFinishes == <>(phase = "done")
EventuallyDrained == (phase = "done" /\ EligibleHead) ~> ~EligibleHead

NoDisjointWitness == ~(layout = "disjoint" /\ phase = "done" /\ history = <<"first", "second">>)
NoBlockedWitness == ~(layout = "loaded" /\ target = 3 /\ phase = "done" /\ Open
                      /\ pool.tickets = <<"holder">> /\ pool.queue = <<"first", "second">>)
NoReleaseRetryWitness == ~("governance" \in retried /\ released /\ phase = "done"
                            /\ history = <<"first", "second">>)
NoCancelRetryWitness == ~("owner" \in retried /\ layout = "disjoint" /\ phase = "done"
                           /\ ~cancelled /\ pool.queue = <<"first">>
                           /\ history = <<"close", "second">>)

\* R02 isolated debt protocol. Existing Init/Next and variable bounds above remain unchanged.
DebtOwners == {"H", "T", "D"}
DebtPools == {"X", "Y"}
DebtReq(o,p) == CASE o="H" -> IF p="X" THEN 2 ELSE 1
                  [] o="T" -> 1
                  [] OTHER -> IF p="Y" THEN 1 ELSE 0
DebtOriginal == <<[owner |-> "H", pool |-> "X", units |-> 2, id |-> 1],
                  [owner |-> "H", pool |-> "Y", units |-> 1, id |-> 1]>>
RECURSIVE DebtSum(_, _)
DebtSum(ts,p) == IF ts= <<>> THEN 0 ELSE (IF Head(ts).pool=p THEN Head(ts).units ELSE 0)+DebtSum(Tail(ts),p)
DebtUsed(s,p) == DebtSum(s.tickets,p)
DebtOwed(s,p) == IF DebtUsed(s,p)>s.cap[p] THEN DebtUsed(s,p)-s.cap[p] ELSE 0
DebtFree(s,p) == IF s.cap[p]>DebtUsed(s,p) THEN s.cap[p]-DebtUsed(s,p) ELSE 0
DebtSnapshot(s,p) == [pool |-> p, capacity |-> s.cap[p], reserved |-> DebtUsed(s,p),
                      debt |-> DebtOwed(s,p), free |-> DebtFree(s,p),
                      queued |-> Len(SelectSeq(s.queue,LAMBDA o : DebtReq(o,p)>0))]
DebtAdmissionUsed(s,p) == IF Fault="debtFalseFree" /\ p="X"
                         THEN DebtSum(SelectSeq(s.tickets,LAMBDA t : t.owner#"H"),p) ELSE DebtUsed(s,p)
DebtFits(s,o) == \A p \in {p \in DebtPools: DebtReq(o,p)>0}: DebtAdmissionUsed(s,p)+DebtReq(o,p)<=s.cap[p]
DebtGrant(s,o) ==
    LET added == IF o="D" THEN <<[owner |-> o, pool |-> "Y", units |-> 1, id |-> s.gen["Y"]+1]>>
                 ELSE <<[owner |-> o, pool |-> "X", units |-> DebtReq(o,"X"), id |-> s.gen["X"]+1],
                         [owner |-> o, pool |-> "Y", units |-> DebtReq(o,"Y"), id |-> s.gen["Y"]+1]>>
    IN [s EXCEPT !.tickets = @ \o added,
                 !.gen = [p \in DebtPools |-> IF DebtReq(o,p)>0 THEN s.gen[p]+1 ELSE s.gen[p]]]
RECURSIVE DebtDrain(_, _)
DebtDrain(s,q) == IF q= <<>> THEN s
                 ELSE IF DebtFits(s,Head(q))
                      THEN DebtDrain([DebtGrant(s,Head(q)) EXCEPT !.queue=Tail(q)],Tail(q)) ELSE s
DebtResizeState(s,p,c,op) ==
    LET resized == [s EXCEPT !.cap[p]=c,
                       !.tickets=IF Fault="debtRevoke" /\ c<s.cap[p]
                                 THEN SelectSeq(@,LAMBDA t : t.owner#"H") ELSE @]
        promoted == IF c>s.cap[p] THEN DebtDrain(resized,resized.queue) ELSE resized
        receipt == [operation |-> op, pool |-> p, capacity |-> c, snapshot |-> DebtSnapshot(promoted,p)]
    IN [promoted EXCEPT !.receipts=Append(@,receipt)]
DebtCut(label,s,v) == [action |-> label, version |-> v, x |-> DebtSnapshot(s,"X"),
                       y |-> DebtSnapshot(s,"Y"), tickets |-> s.tickets, queue |-> s.queue]
DebtTransferred == <<[owner |-> "T", pool |-> "X", units |-> 1, id |-> 2],
                     [owner |-> "T", pool |-> "Y", units |-> 1, id |-> 2],
                     [owner |-> "D", pool |-> "Y", units |-> 1, id |-> 3]>>
DebtInit ==
    /\ layout \in {"debt", "race", "binding"}
    /\ target=IF layout="binding" THEN 3 ELSE 1
    /\ pool=[cap |-> [p \in DebtPools |-> 2], tickets |-> DebtOriginal,
             gen |-> [p \in DebtPools |-> 1],
             queue |-> IF layout="binding" THEN <<>> ELSE <<"T","D">>, receipts |-> <<>>]
    /\ version=0 /\ phase="pending" /\ proposal=pool /\ retried={} /\ released=FALSE
    /\ cancelled=FALSE /\ history= <<>>
DebtPrepare ==
    /\ phase="pending"
    /\ proposal'=[version |-> version, write |-> DebtResizeState(pool,"X",target,"opA")]
    /\ phase'="prepared"
    /\ UNCHANGED <<layout,target,pool,version,retried,released,cancelled,history>>
DebtCommit ==
    /\ phase="prepared"
    /\ IF proposal.version#version /\ Fault#"debtStaleCAS"
       THEN /\ phase'="pending" /\ retried'=retried \cup {"cas"}
            /\ history'=Append(history,DebtCut("rejected",pool,version))
            /\ UNCHANGED <<pool,version>>
       ELSE /\ pool'=proposal.write /\ version'=version+1 /\ phase'="resized"
            /\ history'=Append(history,DebtCut("resizeA",pool',version')) /\ UNCHANGED retried
    /\ UNCHANGED <<layout,target,proposal,released,cancelled>>
DebtRestore ==
    /\ layout="debt" /\ phase="resized"
    /\ pool'=DebtResizeState(pool,"X",2,"restore") /\ version'=version+1 /\ phase'="restored"
    /\ history'=Append(history,DebtCut("restore",pool',version'))
    /\ UNCHANGED <<layout,target,proposal,retried,released,cancelled>>
DebtRelease ==
    /\ ~released /\ ((layout="debt" /\ phase="restored") \/
                       (layout="race" /\ phase \in {"prepared","resized"}))
    /\ LET freed == [pool EXCEPT !.tickets=SelectSeq(@,LAMBDA t : t.owner#"H")]
       IN pool'=DebtDrain(freed,freed.queue)
    /\ released'=TRUE /\ version'=version+1
    /\ phase'=IF phase="prepared" THEN phase ELSE "done"
    /\ history'=Append(history,DebtCut("release",pool',version'))
    /\ UNCHANGED <<layout,target,proposal,retried,cancelled>>
DebtFinishRace ==
    /\ layout="race" /\ phase="resized" /\ released /\ phase'="done"
    /\ UNCHANGED <<layout,target,pool,version,proposal,retried,released,cancelled,history>>
DebtOtherResize ==
    /\ layout="binding" /\ phase="resized"
    /\ pool'=DebtResizeState(pool,"X",1,"opB") /\ version'=version+1 /\ phase'="changed"
    /\ history'=Append(history,DebtCut("resizeB",pool',version'))
    /\ UNCHANGED <<layout,target,proposal,retried,released,cancelled>>
DebtOutcome(s,op,p,c) ==
    LET recorded == CHOOSE r \in Members(s.receipts): r.operation=op
        agrees == (recorded.pool=p \/ Fault="debtIgnorePool") /\
                  (recorded.capacity=c \/ Fault="debtIgnoreCapacity")
    IN [kind |-> IF agrees THEN "applied" ELSE "conflict",
        recordedPool |-> recorded.pool, recordedCapacity |-> recorded.capacity,
        attemptedPool |-> p, attemptedCapacity |-> c,
        snapshot |-> IF agrees /\ Fault="debtCurrentSnapshot" THEN DebtSnapshot(s,p) ELSE recorded.snapshot]
DebtReplay ==
    /\ layout="binding" /\ phase="changed"
    /\ LET saved == pool.receipts[1].snapshot
       IN proposal'=[saved |-> saved,
                     response |-> DebtOutcome(pool,"opA","X",3),
                     beforeVersion |-> version, beforeState |-> pool,
                     poolResponse |-> [kind |-> "not-attempted"], capacityResponse |-> [kind |-> "not-attempted"]]
    /\ version'=IF Fault="debtReplayAppend" THEN version+1 ELSE version
    /\ phase'="replayed"
    /\ UNCHANGED <<layout,target,pool,retried,released,cancelled,history>>
DebtPoolConflict ==
    /\ layout="binding" /\ phase="replayed" /\ phase'="poolChecked"
    /\ proposal'=[proposal EXCEPT !.poolResponse=DebtOutcome(pool,"opA","Y",3)]
    /\ UNCHANGED <<layout,target,pool,version,retried,released,cancelled,history>>
DebtCapacityConflict ==
    /\ layout="binding" /\ phase="poolChecked" /\ phase'="done"
    /\ proposal'=[proposal EXCEPT !.capacityResponse=DebtOutcome(pool,"opA","X",4)]
    /\ UNCHANGED <<layout,target,pool,version,retried,released,cancelled,history>>
DebtNext == DebtPrepare \/ DebtCommit \/ DebtRestore \/ DebtRelease \/ DebtFinishRace \/
            DebtOtherResize \/ DebtReplay \/ DebtPoolConflict \/ DebtCapacityConflict
DebtSpec == DebtInit /\ [][DebtNext]_vars
DebtNoRevocation == released \/ SelectSeq(pool.tickets,LAMBDA t : t.owner="H")=DebtOriginal
DebtNoResurrection == ~released \/ ~\E t \in Members(pool.tickets): t.owner="H"
DebtTransferIdentity == ~released \/ pool.tickets=DebtTransferred
DebtRetainedUnitsBlockAdmission == IF ~released /\ pool.cap["X"]<=2
    THEN SelectSeq(pool.tickets,LAMBDA t : t.owner#"H")= <<>> /\
         pool.queue=(IF layout="binding" THEN <<>> ELSE <<"T","D">>) ELSE TRUE
DebtNoNewOverdraw == ~released \/ (\A p \in DebtPools: DebtUsed(pool,p)<=pool.cap[p])
DebtReplayReadOnly == IF layout="binding" /\ phase \in {"replayed","poolChecked","done"}
                     THEN version=proposal.beforeVersion /\ pool=proposal.beforeState ELSE TRUE
DebtOriginalResponse == IF layout="binding" /\ phase \in {"replayed","poolChecked","done"}
                       THEN proposal.response.kind="applied" /\ proposal.response.snapshot=proposal.saved /\ proposal.saved=history[1].x ELSE TRUE
DebtPoolBinding == IF layout="binding" /\ phase \in {"poolChecked","done"}
                   THEN /\ proposal.poolResponse.kind="conflict"
                        /\ proposal.poolResponse.recordedPool="X"
                        /\ proposal.poolResponse.recordedCapacity=3
                        /\ proposal.poolResponse.attemptedPool="Y"
                        /\ proposal.poolResponse.attemptedCapacity=3
                   ELSE TRUE
DebtCapacityBinding == IF layout="binding" /\ phase="done"
                       THEN /\ proposal.capacityResponse.kind="conflict"
                            /\ proposal.capacityResponse.recordedPool="X"
                            /\ proposal.capacityResponse.recordedCapacity=3
                            /\ proposal.capacityResponse.attemptedPool="X"
                            /\ proposal.capacityResponse.attemptedCapacity=4
                       ELSE TRUE
NoDebtLifecycleWitness == ~(layout="debt" /\ phase="done" /\ Len(history)=3 /\ released /\
    history[1].tickets=DebtOriginal /\ history[1].x.capacity=1 /\ history[1].x.debt=1 /\ history[1].x.free=0 /\
    history[1].queue= <<"T","D">> /\ history[2].tickets=DebtOriginal /\ history[2].x.capacity=2 /\
    history[2].x.debt=0 /\ history[2].x.free=0 /\ history[2].queue= <<"T","D">> /\ pool.tickets=DebtTransferred)
NoDebtRetryWitness == ~(layout="race" /\ phase="done" /\ "cas" \in retried /\ released /\
    version=2 /\ pool.cap["X"]=1 /\ pool.tickets=DebtTransferred /\ DebtOwed(pool,"X")=0)
NoDebtBindingWitness == ~(layout="binding" /\ phase="done" /\ proposal.response.kind="applied" /\ proposal.response.snapshot=proposal.saved /\
    proposal.saved#DebtSnapshot(pool,"X") /\ proposal.poolResponse.kind="conflict" /\
    proposal.capacityResponse.kind="conflict" /\ version=proposal.beforeVersion /\ pool=proposal.beforeState)
=============================================================================
