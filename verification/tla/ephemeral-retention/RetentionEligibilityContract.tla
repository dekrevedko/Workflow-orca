------------------------- MODULE RetentionEligibilityContract -------------------------
EXTENDS Naturals, FiniteSets
Ids == {1,2}
PhysicallyReady(t,i) == i \in t.terminal /\ i \notin t.owners
Eligible(t) == {i \in Ids : PhysicallyReady(t,i) /\ i \notin t.pins /\
  i \notin t.retired /\ t.ord[i] > 0}
Expired(t) == {i \in Eligible(t) : t.clock - t.sample[i] >= 2}
\* With two eligible units and capacity one, the historical later stamp survives.
OverflowVictim(t,remaining) == IF Cardinality(remaining) <= 1 THEN {}
  ELSE {i \in remaining : \E j \in remaining : t.firstOrdinal[i] < t.firstOrdinal[j]}
Expected(t,policy) ==
  LET expired == IF policy \in {"Age","Combined"} THEN Expired(t) ELSE {}
      remaining == Eligible(t) \ expired
  IN expired \cup (IF policy \in {"Count","Combined"} THEN OverflowVictim(t,remaining) ELSE {})
NoPrematureRetirement(t) == \A i \in t.retired :
  t.retiredAt[i].terminal /\ ~t.retiredAt[i].owned /\ ~t.retiredAt[i].pinned
SelectionEffects(t) == t.effectKind \in {"Enforce","Manual"} =>
  /\ t.retired = t.beforeRetired \cup t.expected
  /\ t.cleaning = t.beforeCleaning \cup t.expected
ReceiptReady(t) == t.receipt = {i \in Ids : PhysicallyReady(t,i)}
OrdinalStable(t) == \A i \in Ids : t.ord[i] > 0 => t.ord[i] = t.firstOrdinal[i]
SingleCleanup(t) == \A i \in Ids : t.cleanupCalls[i] <= 1
CleanupOwnership(t) ==
  /\ t.retired = t.cleaning \cup t.cleaned /\ t.cleaning \cap t.cleaned = {}
  /\ \A i \in t.cleaned : t.cleanupCalls[i] = 1
=============================================================================
