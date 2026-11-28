------------------------- MODULE ResourceGrantContract -------------------------
EXTENDS Naturals, FiniteSets
G == {1,2}
R == {"A","B"}
RequestResource(g) == IF g = 1 THEN "A" ELSE "B"
InUse(s, r) == Cardinality({g \in s.held : RequestResource(g) = r})
PhysicalUse(s, r) == Cardinality({g \in s.bodyLive : s.bodyResource[g] = r})
CapacityProtection(s) == \A r \in R :
  /\ InUse(s,r) + (IF r \in s.holders THEN 1 ELSE 0) <= 1
  /\ PhysicalUse(s,r) + (IF r \in s.holders THEN 1 ELSE 0) <= 1
GrantConservation(s) ==
  /\ s.held = s.granted \ {g \in G : s.releases[g] > 0}
  /\ \A g \in G : s.releases[g] <= 1
  /\ \A g \in G : s.releases[g] > 0 => g \in s.granted
  /\ s.releases[0] = 0
  /\ s.held = s.private \cup (IF s.map = 0 THEN {} ELSE {s.map}) \cup s.bodyLive
  /\ s.private \cap s.bodyLive = {}
  /\ s.private \cap (IF s.map = 0 THEN {} ELSE {s.map}) = {}
  /\ s.bodyLive \cap (IF s.map = 0 THEN {} ELSE {s.map}) = {}
ExactAuthority(s) ==
  /\ \A g \in s.transferred : s.blockAtTransfer[g] = g
  /\ \A g \in s.bodyEver : s.bodyResource[g] = RequestResource(g)
MapLeaseRetained(s) == \A g \in s.tasks : s.stage[g] = "mapped" => s.map = g /\ g \in s.held
EventPreserved(s, mode) == mode = "Single" /\ 1 \in s.bodyEver => s.contextEvent[1]
TerminalFencing(s) ==
  /\ ~s.mapAfterTerminal /\ ~s.bodyAfterTerminal
  /\ (s.receipt => s.terminal)
SettlementSound(s) == s.receipt =>
  /\ \A g \in s.tasks : s.stage[g] = "done"
  /\ s.private = {} /\ s.map = 0 /\ s.held = {} /\ s.bodyLive = {} /\ s.lane = 0
NeedsInternal(s, mode) ==
  \/ (\E g \in s.tasks : s.stage[g] \in {"private","ready","checking","matched","laneDone"})
  \/ (\E g \in s.tasks : s.stage[g] = "mapped" /\ s.map = g /\ g \in s.held)
  \/ (\E g \in s.tasks : s.stage[g] = "queued" /\ s.lane = 0)
  \/ (\E g \in s.tasks : s.stage[g] = "returned" /\ s.lane = g)
  \/ (mode = "Consecutive" /\ s.stage[1] = "returned" /\ 2 \notin s.tasks)
  \/ (s.operatorRequest /\ s.stage[1] \in {"laneDone","done"} /\ s.lane = 0)
  \/ (s.terminal /\ ~s.receipt /\ s.held = {} /\ s.lane = 0 /\
      \A g \in s.tasks : s.stage[g] = "done")
=============================================================================
