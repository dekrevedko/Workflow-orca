--------------------------- MODULE ContinuationContract ---------------------------
EXTENDS Naturals, FiniteSets
NoOrphanOnRewind(t) == t.graph = 0 =>
  /\ t.wait = 0 /\ t.active = {} /\ t.scheduled = {} /\ t.map = 0
UnrelatedRetained(t) == t.unrelatedStarted /\ ~t.unrelatedResolved => t.unrelatedHeld
WaitBinding(t) == t.wait # 0 => t.wait = t.graph
NoEarlyCallback(t) == (t.firedGeneration = 1 => t.firedAt >= 1) /\
  (t.firedGeneration = 2 => t.firedAt >= 2)
NoReplay(t) == t.progressCalls <= 1
ProgressRetained(t, mode) == t.logical /\ mode # "Timeout" =>
  ~t.originalActive
TimeoutArm(t, mode) == mode = "Timeout" /\ t.logical => ~t.eligible
ExactTimeoutRelease(t, mode) ==
  mode = "Timeout" /\ t.logical /\ t.phase \in {"observed","done"} =>
    ~t.reserved /\ t.releases = 1
HostCancellation(t) == t.phase = "done" /\ t.stop = "HostGate" => t.status = "Cancelled"
AdmittedToken(t, mode) ==
  mode = "Batch" /\ t.admitted /\ t.observerCancelled => ~t.bodyCancelled
BatchDischarged(t, mode) ==
  mode = "Batch" /\ t.phase \in {"batchRetry","freshDone","done"} =>
    /\ t.completed \cap t.batchScheduled = {}
    /\ t.claims = {}
    /\ \A i \in {1,2} : t.calls[i] <= 1
ReservationHeld(t,mode) == mode = "Timeout" /\ t.logical /\
  t.phase \in {"committed","unwind","outer","release"} => t.reserved /\ t.releases = 0
PendingBatch(t,mode) == mode = "Batch" /\ t.phase = "batchRetry" =>
  t.batchScheduled = (IF t.batchPre THEN {1,2} ELSE {2}) /\ t.claims = {}
FreshSelection(t,mode) == mode = "Batch" /\ t.phase = "freshDone" =>
  /\ t.fresh = (IF t.batchPre THEN {1,2} ELSE {2})
  /\ \A i \in {1,2} : t.enumerations[i] = 1 /\ t.calls[i] = 1
=============================================================================
