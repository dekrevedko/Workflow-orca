--------------------------- MODULE MultiPoolAdmission ---------------------------
EXTENDS Naturals, Sequences, FiniteSets, TLC
CONSTANT Fault
VARIABLES mode, g, gv, wv, live, phase, observed, readLive, proposal,
          selected, addQueue, expected, retried, facts, unsafe, replayed, winner, releaseRequested
vars == <<mode, g, gv, wv, live, phase, observed, readLive, proposal,
          selected, addQueue, expected, retried, facts, unsafe, replayed, winner, releaseRequested>>
Owners == {"H", "T"}
Pools == {"X", "Y"}
Req(o, p) == IF o = "H" THEN (IF p = "X" THEN 1 ELSE 2)
             ELSE (IF p = "X" THEN 1 ELSE 0)
Members(s) == {s[i] : i \in 1..Len(s)}
Zero == [o \in Owners |-> [p \in Pools |-> 0]]
Capacity(p) == 2
Used(s, p) == s.held["H"][p] + s.held["T"][p] + (IF p = "Y" THEN s.blocker ELSE 0)
Fits(s, o) == \A p \in (IF Fault = "firstPool" THEN {"X"} ELSE Pools): Used(s,p) + Req(o,p) <= Capacity(p)
Whole(s, o) == \A p \in Pools: s.held[o][p] = Req(o,p)
Empty(s, o) == \A p \in Pools: s.held[o][p] = 0
Grant(s,o) == [s EXCEPT
    !.held[o] = [p \in Pools |-> IF Fault = "firstTicket" /\ p = "Y" THEN 0 ELSE Req(o,p)],
    !.ids[o] = [p \in Pools |-> IF Req(o,p) > 0 /\ ~(Fault = "firstTicket" /\ p = "Y") THEN s.gen[p]+1 ELSE 0],
    !.gen = [p \in Pools |-> IF Req(o,p)>0 THEN s.gen[p]+1 ELSE s.gen[p]]]
RECURSIVE Pick(_,_,_)
Pick(q,s,allowed) ==
    IF q = <<>> THEN <<>>
    ELSE LET o == Head(q) IN
        IF ~allowed[o] THEN Pick(Tail(q),s,allowed)
        ELSE IF Fits(s,o) THEN <<o>> \o Pick(Tail(q),Grant(s,o),allowed)
        ELSE IF Fault = "bypass" THEN Pick(Tail(q),s,allowed) ELSE <<>>
RECURSIVE Apply(_, _)
Apply(s,chosen) == IF chosen = <<>> THEN s ELSE Apply(Grant(s,Head(chosen)),Tail(chosen))
Init ==
    /\ mode \in {"direct","queue","batch","shortage"}
    /\ g = [held |-> Zero, ids |-> Zero, gen |-> [p \in Pools |-> 0],
             queue |-> IF mode \in {"batch","shortage"} THEN <<"H","T">> ELSE <<>>,
             blocker |-> IF mode = "direct" THEN 0 ELSE 1, mark |-> FALSE]
    /\ gv = 0 /\ wv = [o \in Owners |-> 0] /\ live = [o \in Owners |-> TRUE]
    /\ phase = "ready" /\ observed = [o \in Owners |-> 0] /\ readLive = live
    /\ proposal = g /\ selected = <<>> /\ addQueue = FALSE /\ expected = 0
    /\ retried = {} /\ facts = {} /\ unsafe = {} /\ replayed = FALSE /\ winner = FALSE /\ releaseRequested = FALSE
ReadH ==
    /\ phase = "ready"
    /\ observed' = [observed EXCEPT !["H"] = wv["H"]]
    /\ readLive' = [readLive EXCEPT !["H"] = live["H"]]
    /\ proposal' = g /\ expected' = gv /\ phase' = "readT"
    /\ UNCHANGED <<mode,g,gv,wv,live,selected,addQueue,retried,facts,unsafe,replayed,winner,releaseRequested>>
ReadT ==
    /\ phase = "readT"
    /\ observed' = [observed EXCEPT !["T"] = wv["T"]]
    /\ readLive' = [readLive EXCEPT !["T"] = live["T"]]
    /\ phase' = "prepare"
    /\ UNCHANGED <<mode,g,gv,wv,live,proposal,selected,addQueue,expected,retried,facts,unsafe,replayed,winner,releaseRequested>>
Prepare ==
    /\ phase = "prepare"
    /\ LET s == IF mode = "batch" \/ releaseRequested THEN [proposal EXCEPT !.blocker = 0] ELSE proposal
           isAcquire == s.queue = <<>> /\ Empty(s,"H")
           chosen == IF isAcquire THEN IF readLive["H"] /\ Fits(s,"H") THEN <<"H">> ELSE <<>>
                     ELSE Pick(s.queue,s,readLive)
           queueIt == isAcquire /\ readLive["H"] /\ chosen = <<>>
           granted == Apply(s,chosen)
       IN /\ selected' = chosen /\ addQueue' = queueIt
          /\ proposal' = [granted EXCEPT !.queue = IF queueIt THEN <<"H">>
                              ELSE SelectSeq(s.queue,LAMBDA o : o \notin Members(chosen))]
          /\ facts' = facts
    /\ phase' = "prepared"
    /\ UNCHANGED <<mode,g,gv,wv,live,observed,readLive,expected,retried,unsafe,replayed,winner,releaseRequested>>
NormalGuards == Members(selected) \cup (IF addQueue THEN {"H"} ELSE {})
Guarded == IF Fault = "noGrantFence" /\ mode = "direct" THEN {}
           ELSE IF Fault = "noQueueFence" /\ addQueue THEN Members(selected)
           ELSE IF Fault = "noSecondFence" /\ selected = <<"H","T">> THEN NormalGuards \ {"T"}
           ELSE NormalGuards
OwnerConflict == \E o \in Guarded: observed[o] # wv[o]
GovConflict == expected # gv /\ Fault # "staleCAS"
NoWrite == selected = <<>> /\ ~addQueue /\ ~(mode="batch" \/ releaseRequested)
Blocked == mode="shortage" /\ g.queue = <<"H","T">> /\ live["H"] /\ live["T"]
           /\ Empty(g,"H") /\ Empty(g,"T") /\ g.blocker=1
           /\ Used(g,"X")+Req("H","X")<=Capacity("X")
           /\ Used(g,"Y")+Req("H","Y")>Capacity("Y") /\ Fits(g,"T")
Commit ==
    /\ phase = "prepared"
    /\ IF NoWrite
       THEN /\ phase'="done" /\ UNCHANGED <<g,gv,unsafe,retried>>
            /\ facts'=facts \cup (IF Blocked THEN {"blocked"} ELSE {})
                             \cup (IF mode \in {"direct","queue"} /\ ~live["H"] THEN {"rejected"} ELSE {})
       ELSE IF OwnerConflict \/ GovConflict
       THEN /\ phase' = "ready" /\ retried' = retried \cup
                (IF OwnerConflict THEN {"owner"} ELSE {}) \cup (IF GovConflict THEN {"governance"} ELSE {})
            /\ UNCHANGED <<g,gv,facts,unsafe>>
       ELSE /\ phase' = "done" /\ g' = proposal /\ gv' = IF proposal=g THEN gv ELSE gv+1
            /\ unsafe' = unsafe \cup {o \in Members(selected) : ~live[o]}
                          \cup (IF addQueue /\ ~live["H"] THEN {"queue"} ELSE {})
            /\ facts' = facts \cup
                (IF Whole(proposal,"H") THEN {"whole"} ELSE {}) \cup
                (IF selected = <<"H","T">> THEN {"batch"} ELSE {}) \cup
                (IF "owner" \in retried /\ selected = <<"H">> /\ ~live["T"] THEN {"ownerRetry"} ELSE {}) \cup
                (IF "governance" \in retried /\ Whole(proposal,"H") /\ proposal.mark THEN {"casRetry"} ELSE {}) \cup
                (IF mode = "shortage" /\ live["H"] /\ ~Whole(proposal,"H") /\ Whole(proposal,"T") THEN {"bypassed"} ELSE {})
            /\ UNCHANGED retried
    /\ UNCHANGED <<mode,wv,live,observed,readLive,proposal,selected,addQueue,expected,replayed,winner,releaseRequested>>
Close(o) ==
    /\ live[o] /\ live' = [live EXCEPT ![o] = FALSE] /\ wv' = [wv EXCEPT ![o] = @+1]
    /\ facts' = facts \cup (IF Whole(g,o) THEN {"grantThenClose"} ELSE {})
    /\ UNCHANGED <<mode,g,gv,phase,observed,readLive,proposal,selected,addQueue,expected,retried,unsafe,replayed,winner,releaseRequested>>
UnrelatedWrite ==
    /\ ~winner /\ winner' = TRUE /\ g' = [g EXCEPT !.mark = TRUE] /\ gv' = gv+1
    /\ UNCHANGED <<mode,wv,live,phase,observed,readLive,proposal,selected,addQueue,expected,retried,facts,unsafe,replayed,releaseRequested>>
FreeBlocker ==
    /\ mode \in {"shortage","queue"} /\ phase = "done" /\ g.blocker=1 /\ ~releaseRequested
    /\ releaseRequested'=TRUE /\ phase'="ready"
    /\ UNCHANGED <<mode,g,gv,wv,live,observed,readLive,proposal,selected,addQueue,expected,retried,facts,unsafe,replayed,winner>>
Replay ==
    /\ phase="done" /\ Whole(g,"H") /\ ~replayed /\ replayed'=TRUE
    /\ LET after == IF Fault="replayDebit" THEN [g EXCEPT !.held["H"]["X"]=@+1] ELSE g
           ver == IF Fault="replayDebit" THEN gv+1 ELSE gv
       IN /\ g'=after /\ gv'=ver
          /\ facts'=facts \cup {"replay"} \cup (IF after # g \/ ver # gv THEN {"replayChanged"} ELSE {})
    /\ UNCHANGED <<mode,wv,live,phase,observed,readLive,proposal,selected,addQueue,expected,retried,unsafe,winner,releaseRequested>>
Next == ReadH \/ ReadT \/ Prepare \/ Commit \/ (\E o \in Owners: Close(o)) \/ UnrelatedWrite \/ FreeBlocker \/ Replay
Spec == Init /\ [][Next]_vars
WholeRequestOrNone == \A o \in Owners: Empty(g,o) \/ Whole(g,o)
CapacitySafety == \A p \in Pools: Used(g,p)<=Capacity(p)
AdmissionSafety == unsafe={}
WinnerPreserved == winner => g.mark
FifoSafety == "bypassed" \notin facts
ReplayReadOnly == "replayChanged" \notin facts
GenerationSafety == /\ \A p \in Pools: g.held["H"][p]>0 /\ g.held["T"][p]>0 => g.ids["H"][p] # g.ids["T"][p]
                    /\ \A o \in Owners: \A p \in Pools: (g.held[o][p]>0 => 0<g.ids[o][p] /\ g.ids[o][p]<=g.gen[p])
NoRejectedWitness == "rejected" \notin facts
NoWholeWitness == "whole" \notin facts
NoBlockedWitness == "blocked" \notin facts
NoBatchWitness == "batch" \notin facts
NoOwnerRetryWitness == "ownerRetry" \notin facts
NoCasRetryWitness == "casRetry" \notin facts
NoReplayWitness == "replay" \notin facts
NoGrantThenCloseWitness == "grantThenClose" \notin facts
=============================================================================
