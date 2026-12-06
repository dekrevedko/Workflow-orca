----------------------- MODULE DagPreparedAdmission -----------------------
EXTENDS Naturals, FiniteSets, TLC

CONSTANTS HostCount, Layout, Fault, MaxMaps, MaxAttempts, MaxGrants, Purposes, BadKinds, Entries, Watch
ASSUME /\ HostCount \in {1, 2}
       /\ Layout \in {"Ranked", "Independent"}
       /\ Fault \in {"None", "SkipRank", "WidenCapacity", "AcceptReceipt",
                     "IgnoreFence", "DropStart", "ForgetHeld", "SkipVersion", "AlterInput"}
       /\ MaxMaps = 2 /\ MaxAttempts = 2 /\ MaxGrants = 5
       /\ Purposes \subseteq {"Admission", "Join", "Cancel"}
       /\ BadKinds \subseteq {"Copy", "Foreign"}
       /\ Entries \subseteq {"Scheduler", "Direct", "Captured"}
       /\ Watch \in {"Safety", "Rank", "Version", "Lower", "Fence", "Barrier", "Replacement"}

Hosts == 1..HostCount
Nodes == {"A", "C", "B"}
Token(h, m) == (h - 1) * MaxMaps + m
Limit(h) == IF h = 1 THEN 2 ELSE 1
Ordinal(n) == IF n = "A" THEN 0 ELSE IF n = "C" THEN 1
              ELSE IF Layout = "Ranked" THEN 2 ELSE 1
Busy(ns) == Cardinality({n \in Nodes : ns[n] \in {"Active", "Cancelling"}})
Lowest(ns) == LET ready == {n \in Nodes : ns[n] = "Ready"}
              IN IF ready = {} THEN "None"
                 ELSE CHOOSE n \in ready : \A m \in ready : Ordinal(n) <= Ordinal(m)

VARIABLE s
RunKey == "run-1"
FP(value) == IF value = 42 THEN "fp42" ELSE "fp43"
Datum(h, m) == [issuer |-> h, generation |-> m, run |-> RunKey,
    binding |-> "graph-v1", input |-> 42, fp |-> "fp42", child |-> "B-child"]
Origins == {Datum(h, m) : h \in Hosts, m \in 1..MaxMaps}
OriginOf(t) == CHOOSE d \in Origins : Token(d.issuer, d.generation) = t
EmptyData == [issuer |-> 0, generation |-> 0, run |-> "None", binding |-> "None",
    input |-> 0, fp |-> "None", child |-> "None"]
EmptyStored == [run |-> "None", binding |-> "None", input |-> 0, fp |-> "None", child |-> "None"]
StoredFrom(d) == [run |-> d.run, binding |-> d.binding, input |-> d.input,
    fp |-> d.fp, child |-> d.child]
EmptyNotice == [run |-> "None", node |-> "None"]
EmptySnap == [phase |-> "None", nodes |-> [n \in Nodes |-> "Disabled"], v |-> 0, stored |-> FALSE]
EmptyFrame == [receipt |-> 0, run |-> "None", binding |-> "None", input |-> 0,
    fp |-> "None", child |-> "None", startRun |-> "None", startNode |-> "None"]
Frame(l) == LET value == IF Fault = "AlterInput" THEN 43 ELSE l.data.input
            IN [receipt |-> l.offered, run |-> l.data.run, binding |-> l.data.binding,
                input |-> value, fp |-> FP(value), child |-> l.data.child,
                startRun |-> l.data.run, startNode |-> "B"]
Snapshot(st) == [phase |-> st.phase, nodes |-> st.nodes, v |-> st.v, stored |-> st.stored]
Registered(st, h, t) == t \in st.issued /\ t \in {Token(h, m) : m \in 1..MaxMaps}
LocalLive(st, h, l) == st.local[h] = l.fence
Live(st, h, l) == /\ st.turn.host = h /\ st.turn.epoch = l.fence
                  /\ st.turn.purpose = "Admission" /\ ~st.turn.spent /\ ~st.turn.released

Reason(st, h, l) ==
    IF ~Registered(st, h, l.offered) THEN "Receipt"
    ELSE IF l.snap.stored THEN "Existing"
    ELSE IF l.snap.phase # "Running" \/ l.snap.nodes["B"] # "Ready" THEN "Stopped"
    ELSE IF l.snap.v # l.expected THEN "Version"
    ELSE IF Lowest(l.snap.nodes) # "B" THEN "Rank"
    ELSE IF Busy(l.snap.nodes) >= Limit(h) THEN "Capacity"
    ELSE "Submit"
Response(reason) == CASE reason = "Receipt" -> "IntegrityConflict"
                     [] reason = "Existing" -> "Existing"
                     [] reason = "Stopped" -> "AdmissionStopped"
                     [] reason = "Version" -> "VersionConflict"
                     [] reason \in {"Rank", "Capacity"} -> "CapacityDeferred"
                     [] OTHER -> "Committed"
NativeOracle(st, h, l) ==
    IF st.v # l.expected THEN "VersionConflict"
    ELSE IF ~Live(st, h, l) THEN "StaleFence"
    ELSE IF st.phase # "Running" \/ st.nodes["B"] # "Ready"
            \/ Lowest(st.nodes) # "B" THEN "ProtocolInvalid"
    ELSE "Committed"

Reply(st, h, code, where, expected, reason) ==
    LET l == st.lanes[h]
        bad == code # expected
        keep == l.path = "Direct" \/ code \in {"CapacityDeferred", "VersionConflict", "StaleFence", "LocalStale"}
        token == IF keep THEN l.token ELSE 0
        clean == [stage |-> IF token = 0 THEN "Idle" ELSE "Prepared", path |-> l.path,
            maps |-> l.maps, token |-> token, offered |-> 0, attempts |-> l.attempts,
            mode |-> "Captured", fence |-> 0, expected |-> 0, snap |-> EmptySnap,
            reason |-> "None", withStart |-> TRUE, data |-> EmptyData, frame |-> EmptyFrame]
    IN [st EXCEPT
        !.lanes[h] = clean, !.local[h] = 0,
        !.turn.released = @ \/ (l.path = "Scheduler" /\ st.turn.epoch = l.fence /\ st.turn.host = h),
        !.badResponse = @ \/ bad,
        !.badReceipt = @ \/ (reason = "Receipt" /\ code # "IntegrityConflict"),
        !.badNative = @ \/ (where = "Native" /\ reason = "Submit" /\ bad),
        !.rankProtocol = @ \/ (where = "Native" /\ reason = "Rank"
            /\ code = "ProtocolInvalid" /\ st.v = l.expected /\ Live(st, h, l)),
        !.conflicts[h] = IF code = "VersionConflict" THEN @ \cup {l.offered} ELSE @,
        !.fenceRejected[h] = IF where = "Native" /\ code = "StaleFence"
            /\ st.v = l.expected /\ st.turn.purpose = "Admission"
            /\ st.turn.host = h THEN @ \cup {l.offered} ELSE @,
        !.lowDeferred = @ \/ (h = 2 /\ l.path = "Direct" /\ reason = "Capacity" /\ code = "CapacityDeferred"),
        !.copyRejected[h] = @ \/ (reason = "Receipt" /\ code = "IntegrityConflict"),
        !.foreignRejected[h] = @ \/ (reason = "Receipt" /\ code = "IntegrityConflict" /\ l.offered \in st.issued),
        !.rejectedAt[h] = IF reason = "Receipt" /\ code = "IntegrityConflict" THEN l.maps ELSE @,
        !.stoppedReceipt = @ \/ (reason = "Stopped" /\ code = "AdmissionStopped")]

InitialNodes == [n \in Nodes |-> IF n = "A" THEN "Active"
    ELSE IF n = "C" THEN IF Layout = "Ranked" THEN "Pending" ELSE "Disabled"
    ELSE "Ready"]
Init ==
    LET snap == [phase |-> "Running", nodes |-> InitialNodes, v |-> 2, stored |-> FALSE]
    IN s = [
        nodes |-> InitialNodes, phase |-> "Running", v |-> 2, stored |-> FALSE, storedData |-> EmptyStored,
        turn |-> [host |-> 1, epoch |-> 1, purpose |-> "Admission", spent |-> FALSE, released |-> FALSE],
        local |-> [h \in Hosts |-> 0],
        lastBound |-> [h \in Hosts |-> 0],
        lanes |-> [h \in Hosts |-> [stage |-> "Idle", maps |-> 0, token |-> 0,
            offered |-> 0, attempts |-> 0, mode |-> "Captured", fence |-> 0,
            expected |-> 0, snap |-> EmptySnap, reason |-> "None", withStart |-> TRUE,
            path |-> "Scheduler", data |-> EmptyData, frame |-> EmptyFrame]],
        issued |-> {}, badUsed |-> {}, discarded |-> {}, aJoined |-> FALSE,
        cAdmitted |-> FALSE, cJoined |-> FALSE, barrierHadMap |-> FALSE,
        notices |-> [n \in Nodes |-> IF n = "A" THEN [run |-> RunKey, node |-> "A"] ELSE EmptyNotice],
        audit |-> [registered |-> TRUE, preV |-> 0, expected |-> 0, live |-> TRUE,
            slots |-> 0, limit |-> 1, eligible |-> TRUE, host |-> 1, token |-> 0, origin |-> EmptyData],
        conflicts |-> [h \in Hosts |-> {}], fenceRejected |-> [h \in Hosts |-> {}],
        copyRejected |-> [h \in Hosts |-> FALSE], lowDeferred |-> FALSE,
        foreignRejected |-> [h \in Hosts |-> FALSE], rejectedAt |-> [h \in Hosts |-> 0],
        postRejectMint |-> [h \in Hosts |-> {}],
        stoppedReceipt |-> FALSE, reused |-> FALSE, fenceRecovered |-> FALSE,
        lowerSuccess |-> FALSE, replacementMinted |-> FALSE,
        badResponse |-> FALSE, badReceipt |-> FALSE, badNative |-> FALSE,
        rankProtocol |-> FALSE]

BeginMap(h, path) ==
    /\ path \in Entries
    /\ s.phase = "Running" /\ s.nodes["B"] = "Ready"
    /\ (path # "Scheduler" \/ (Lowest(s.nodes) = "B" /\ Busy(s.nodes) < Limit(h)))
    /\ s.lanes[h].stage = "Idle" /\ s.lanes[h].maps < MaxMaps
    /\ s' = [s EXCEPT !.lanes[h].stage = "Mapping", !.lanes[h].maps = @ + 1, !.lanes[h].path = path]
FinishMap(h) ==
    /\ s.lanes[h].stage = "Mapping" /\ s.nodes["B"] = "Ready"
    /\ LET t == Token(h, s.lanes[h].maps)
       IN s' = [s EXCEPT !.lanes[h].stage = "Prepared",
            !.lanes[h].token = t, !.issued = @ \cup {t},
            !.postRejectMint[h] = IF s.copyRejected[h] /\ s.lanes[h].maps > s.rejectedAt[h]
                                  THEN @ \cup {t} ELSE @]
Rescan(h) ==
    /\ s.lanes[h].stage = "Prepared"
    /\ s.lanes[h].path = "Scheduler"
    /\ (s.phase # "Running" \/ Lowest(s.nodes) # "B")
    /\ s' = [s EXCEPT !.lanes[h].stage = "Idle", !.lanes[h].token = 0,
        !.discarded = IF s.phase = "Running" /\ Lowest(s.nodes) = "C"
                     THEN @ \cup {h} ELSE @]
WaitForTurn(h) ==
    /\ s.lanes[h].stage = "Prepared" /\ s.lanes[h].attempts < MaxAttempts
    /\ (s.lanes[h].path # "Scheduler" \/ (s.phase = "Running" /\ Lowest(s.nodes) = "B" /\ Busy(s.nodes) < Limit(h)))
    /\ s' = [s EXCEPT !.lanes[h].stage = "Waiting",
        !.lanes[h].offered = s.lanes[h].token, !.lanes[h].data = OriginOf(s.lanes[h].token)]
Bind(h) ==
    /\ s.lanes[h].stage = "Waiting" /\ s.lanes[h].attempts < MaxAttempts
    /\ s.turn.host = h /\ s.turn.purpose = "Admission" /\ ~s.turn.spent /\ ~s.turn.released
    /\ (s.lanes[h].path # "Scheduler" \/ s.turn.epoch > s.lastBound[h])
    /\ s' = [s EXCEPT !.lanes[h].stage = "Bound",
        !.lanes[h].mode = IF s.lanes[h].path = "Captured" THEN "Captured" ELSE "Direct",
        !.lanes[h].fence = s.turn.epoch, !.lanes[h].expected = s.v,
        !.lanes[h].attempts = @ + 1, !.local[h] = s.turn.epoch, !.lastBound[h] = s.turn.epoch]
ExistingCall(h) ==
    /\ "Direct" \in Entries
    /\ s.stored /\ s.lanes[h].token # 0 /\ s.lanes[h].stage = "Prepared"
    /\ s.lanes[h].attempts < MaxAttempts
    /\ s' = [s EXCEPT !.lanes[h].stage = "Bound", !.lanes[h].mode = "Direct",
        !.lanes[h].path = "Direct", !.lanes[h].data = OriginOf(s.lanes[h].token),
        !.lanes[h].offered = s.lanes[h].token, !.lanes[h].fence = 0,
        !.lanes[h].expected = 0, !.lanes[h].attempts = @ + 1]
ForeignCall(h, kind) ==
    /\ "Direct" \in Entries
    /\ kind \in BadKinds
    /\ h \notin s.badUsed /\ s.lanes[h].stage \in {"Idle", "Prepared"}
    /\ s.lanes[h].attempts < MaxAttempts
    /\ \E other \in Hosts \ {h} : \E m \in 1..MaxMaps :
      /\ Token(other, m) \in s.issued /\ s.lanes[other].token = Token(other, m)
      /\ s' = [s EXCEPT !.badUsed = @ \cup {h},
        !.lanes[h].stage = "Bound", !.lanes[h].mode = "Direct",
        !.lanes[h].path = "Direct", !.lanes[h].data = Datum(other, m),
        !.lanes[h].offered = IF kind = "Copy" THEN HostCount * MaxMaps + h ELSE Token(other, m),
        !.lanes[h].fence = s.turn.epoch, !.lanes[h].expected = s.v,
        !.lanes[h].attempts = @ + 1]
CheckLocal(h) ==
    /\ s.lanes[h].stage = "Bound"
    /\ LET l == s.lanes[h]
       IN IF ~Registered(s, h, l.offered) /\ Fault # "AcceptReceipt"
          THEN s' = Reply(s, h, "IntegrityConflict", "Front", "IntegrityConflict", "Receipt")
          ELSE IF l.mode = "Captured" /\ ~LocalLive(s, h, l)
          THEN s' = Reply(s, h, "LocalStale", "Front", "LocalStale", "Local")
          ELSE s' = [s EXCEPT !.lanes[h].stage = "Checked"]
ReadSnapshot(h) ==
    /\ s.lanes[h].stage = "Checked"
    /\ s' = [s EXCEPT !.lanes[h].stage = "Read", !.lanes[h].snap = Snapshot(s)]
Front(h) ==
    /\ s.lanes[h].stage = "Read"
    /\ LET l == s.lanes[h]
           reason == Reason(s, h, l)
           code == IF l.snap.stored THEN "Existing"
               ELSE IF l.snap.phase # "Running" \/ l.snap.nodes["B"] # "Ready" THEN "AdmissionStopped"
               ELSE IF l.snap.v # l.expected THEN "VersionConflict"
               ELSE IF Lowest(l.snap.nodes) # "B" /\ Fault # "SkipRank" THEN "CapacityDeferred"
               ELSE IF Busy(l.snap.nodes) >= Limit(h) /\ Fault # "WidenCapacity" THEN "CapacityDeferred"
               ELSE "Submit"
       IN IF code = "Submit"
          THEN s' = [s EXCEPT !.lanes[h].stage = "Append",
              !.lanes[h].reason = reason, !.lanes[h].withStart = (Fault # "DropStart"),
              !.lanes[h].frame = Frame(l)]
          ELSE s' = Reply(s, h, code, "Front", Response(reason), reason)
Backend(h) ==
    /\ s.lanes[h].stage = "Append"
    /\ LET l == s.lanes[h]
           code == IF s.v # l.expected /\ Fault # "SkipVersion" THEN "VersionConflict"
               ELSE IF ~Live(s, h, l) /\ Fault # "IgnoreFence" THEN "StaleFence"
               ELSE IF s.phase # "Running" \/ s.nodes["B"] # "Ready"
                   \/ Lowest(s.nodes) # "B" THEN "ProtocolInvalid"
               ELSE "Committed"
           expected == IF l.reason = "Submit" THEN NativeOracle(s, h, l)
                       ELSE Response(l.reason)
           replied == Reply(s, h, code, "Native", expected, l.reason)
       IN IF code # "Committed" THEN s' = replied
          ELSE s' = [replied EXCEPT
              !.stored = TRUE, !.storedData = StoredFrom(l.frame),
              !.nodes["B"] = "Active", !.v = @ + 1, !.turn.spent = TRUE,
              !.notices["B"] = IF l.withStart THEN [run |-> l.frame.startRun, node |-> l.frame.startNode] ELSE @,
              !.audit = [registered |-> Registered(s, h, l.offered),
                  preV |-> s.v, expected |-> l.expected, live |-> Live(s, h, l),
                  slots |-> Busy(s.nodes), limit |-> Limit(s.turn.host),
                  eligible |-> (s.phase = "Running" /\ s.nodes["B"] = "Ready" /\ Lowest(s.nodes) = "B"),
                  host |-> h, token |-> l.frame.receipt,
                  origin |-> IF Registered(s, h, l.frame.receipt) THEN OriginOf(l.frame.receipt) ELSE EmptyData],
              !.reused = l.offered \in s.conflicts[h] /\ s.lanes[h].maps = 1,
              !.fenceRecovered = l.offered \in s.fenceRejected[h],
              !.lowerSuccess = h = 2 /\ l.path = "Direct" /\ s.lowDeferred /\ s.aJoined,
              !.replacementMinted = s.foreignRejected[h] /\ l.frame.receipt \in s.postRejectMint[h]
                  /\ Registered(s, h, l.frame.receipt)]

Grant(h, purpose, releaseOld) ==
    /\ s.turn.epoch < MaxGrants /\ purpose \in Purposes
    /\ (s.phase = "Running" \/ Busy(s.nodes) > 0)
    /\ (h # s.turn.host \/ releaseOld)
    /\ (CASE purpose = "Admission" -> (s.nodes["B"] = "Ready" \/ s.nodes["C"] = "Ready"
              \/ \E host \in Hosts : s.lanes[host].stage = "Waiting" /\ s.lanes[host].path = "Direct")
         [] purpose = "Join" -> \E n \in {"A", "C"} : s.nodes[n] \in {"Active", "Cancelling"}
         [] purpose = "Cancel" -> s.phase = "Running")
    /\ s' = [s EXCEPT !.turn = [host |-> h, epoch |-> s.turn.epoch + 1,
            purpose |-> purpose, spent |-> FALSE, released |-> FALSE],
        !.local = [host \in Hosts |-> IF host = h \/ (host = s.turn.host /\ releaseOld)
                    THEN 0 ELSE s.local[host]],
        !.nodes["A"] = IF Fault = "ForgetHeld" /\ h = 2 /\ ~s.aJoined THEN "Done" ELSE @]
JoinA ==
    /\ s.turn.purpose = "Join" /\ ~s.turn.spent /\ ~s.turn.released
    /\ s.nodes["A"] \in {"Active", "Cancelling"} /\ ~s.aJoined
    /\ s' = [s EXCEPT !.nodes["A"] = "Done", !.aJoined = TRUE, !.v = @ + 1,
        !.turn.spent = TRUE, !.nodes["C"] = IF Layout = "Ranked" /\ s.phase = "Running"
            /\ s.nodes["C"] = "Pending" THEN "Ready" ELSE @]
AdmitC ==
    /\ Layout = "Ranked" /\ s.phase = "Running" /\ s.nodes["C"] = "Ready"
    /\ Lowest(s.nodes) = "C" /\ s.turn.purpose = "Admission" /\ ~s.turn.spent /\ ~s.turn.released
    /\ Busy(s.nodes) < Limit(s.turn.host)
    /\ s' = [s EXCEPT !.nodes["C"] = "Active", !.cAdmitted = TRUE,
        !.notices["C"] = [run |-> RunKey, node |-> "C"], !.v = @ + 1, !.turn.spent = TRUE]
JoinC ==
    /\ s.turn.purpose = "Join" /\ ~s.turn.spent /\ ~s.turn.released
    /\ s.nodes["C"] \in {"Active", "Cancelling"} /\ ~s.cJoined
    /\ s' = [s EXCEPT !.nodes["C"] = "Done", !.cJoined = TRUE,
        !.v = @ + 1, !.turn.spent = TRUE]
Barrier ==
    /\ s.phase = "Running" /\ s.turn.purpose = "Cancel" /\ ~s.turn.spent /\ ~s.turn.released
    /\ s' = [s EXCEPT !.phase = "Stopping", !.v = @ + 1, !.turn.spent = TRUE,
        !.barrierHadMap = \E h \in Hosts : s.lanes[h].maps > 0,
        !.nodes = [n \in Nodes |-> IF s.nodes[n] \in {"Pending", "Ready"} THEN "Cancelled"
            ELSE IF s.nodes[n] = "Active" THEN "Cancelling" ELSE s.nodes[n]]]

Next == \/ \E h \in Hosts : (\E path \in Entries : BeginMap(h, path))
            \/ FinishMap(h) \/ Rescan(h) \/ WaitForTurn(h)
            \/ ExistingCall(h) \/ (\E kind \in BadKinds : ForeignCall(h, kind))
            \/ CheckLocal(h) \/ ReadSnapshot(h) \/ Front(h) \/ Backend(h) \/ Bind(h)
        \/ \E h \in Hosts : \E purpose \in Purposes : \E releaseOld \in BOOLEAN : Grant(h, purpose, releaseOld)
        \/ JoinA \/ AdmitC \/ JoinC \/ Barrier
Spec == Init /\ [][Next]_s

TypeOK == /\ s.v \in 2..7 /\ s.turn.epoch \in 1..MaxGrants /\ s.turn.host \in Hosts
          /\ s.nodes \in [Nodes -> {"Active", "Pending", "Ready", "Done", "Disabled", "Cancelled", "Cancelling"}]
          /\ \A h \in Hosts : s.lanes[h].maps \in 0..MaxMaps /\ s.lanes[h].attempts \in 0..MaxAttempts
PriorAdmissionRetained == s.aJoined \/ s.nodes["A"] \in {"Active", "Cancelling"}
RegisteredReceiptOnly == (~s.stored \/ s.audit.registered) /\ ~s.badReceipt
CapacityAtCommit == ~s.stored \/ s.audit.slots < s.audit.limit
LiveFenceAtCommit == ~s.stored \/ s.audit.live
VersionAtCommit == ~s.stored \/ s.audit.expected = s.audit.preV
EligibleAtCommit == ~s.stored \/ s.audit.eligible
MappedBindingAtCommit == ~s.stored \/ (s.audit.registered /\ s.storedData = StoredFrom(s.audit.origin))
InputHasActualStart == ~s.stored \/ (s.notices["B"] = [run |-> RunKey, node |-> "B"]
    /\ s.storedData.child = "B-child")
RankDefersBeforeNative == ~s.rankProtocol
NativeResultOrdering == ~s.badNative
ResponseContract == ~s.badResponse
Safety == /\ TypeOK /\ PriorAdmissionRetained /\ RegisteredReceiptOnly /\ CapacityAtCommit
          /\ LiveFenceAtCommit /\ VersionAtCommit /\ EligibleAtCommit /\ MappedBindingAtCommit /\ InputHasActualStart
          /\ RankDefersBeforeNative /\ NativeResultOrdering /\ ResponseContract

NoRankInvalidation == ~(Layout = "Ranked" /\ s.stored /\ s.audit.host \in s.discarded
    /\ s.cAdmitted /\ s.lanes[s.audit.host].maps = 2)
NoRetainedVersionRetry == ~(Layout = "Independent" /\ s.stored /\ s.reused)
NoLowerLimitSuccess == ~(s.stored /\ s.lowerSuccess)
NoNativeFenceRecovery == ~(s.stored /\ s.fenceRecovered)
NoBarrierRetention == ~(s.phase = "Stopping" /\ ~s.aJoined /\ s.barrierHadMap
    /\ s.stoppedReceipt /\ ~s.stored /\ s.nodes["A"] = "Cancelling")
NoReplacementMint == ~(s.stored /\ s.replacementMinted)

\* The omitted fields are historical observations. They do not enable source
\* actions or change their core successors. Per-attempt buffers are reset on
\* return; each is overwritten before its next use. Every checked predicate
\* is included below. Witness-only monitors are retained for their own layout.
SafetyProjection ==
    [type |-> TypeOK, held |-> PriorAdmissionRetained, receipt |-> RegisteredReceiptOnly,
     capacity |-> CapacityAtCommit, fence |-> LiveFenceAtCommit, version |-> VersionAtCommit,
     eligibility |-> EligibleAtCommit, binding |-> MappedBindingAtCommit,
     pair |-> InputHasActualStart, rank |-> RankDefersBeforeNative,
     native |-> NativeResultOrdering, response |-> ResponseContract]
WitnessProjection ==
    CASE Watch = "Rank" -> [discarded |-> s.discarded, committedHost |-> s.audit.host]
      [] Watch = "Version" -> [conflicts |-> s.conflicts, reused |-> s.reused]
      [] Watch = "Lower" -> [deferred |-> s.lowDeferred, success |-> s.lowerSuccess]
      [] Watch = "Fence" -> [rejected |-> s.fenceRejected, recovered |-> s.fenceRecovered]
      [] Watch = "Barrier" -> [prepared |-> s.barrierHadMap, stopped |-> s.stoppedReceipt]
      [] Watch = "Replacement" -> [rejected |-> s.copyRejected, foreign |-> s.foreignRejected,
           rejectedAt |-> s.rejectedAt, postMint |-> s.postRejectMint, success |-> s.replacementMinted]
      [] OTHER -> "None"
SourceView ==
    [nodes |-> s.nodes, phase |-> s.phase, version |-> s.v, turn |-> s.turn,
     local |-> s.local, lastBound |-> s.lastBound, lanes |-> s.lanes,
     issued |-> s.issued, badUsed |-> s.badUsed, joinedA |-> s.aJoined,
     admittedC |-> s.cAdmitted, joinedC |-> s.cJoined, stored |-> s.stored,
     storedData |-> s.storedData, notices |-> s.notices,
     badResponse |-> s.badResponse, badReceipt |-> s.badReceipt,
     badNative |-> s.badNative, rankProtocol |-> s.rankProtocol,
     predicates |-> SafetyProjection, witness |-> WitnessProjection]
=============================================================================
