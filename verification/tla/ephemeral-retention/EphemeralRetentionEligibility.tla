------------------------- MODULE EphemeralRetentionEligibility -------------------------
EXTENDS Naturals, FiniteSets
CONSTANTS Policy, Mutation, Witness
VARIABLE s
C == INSTANCE RetentionEligibilityContract
Ids == {1,2}
Cut(t) == [terminal |-> t.terminal, owners |-> t.owners, pins |-> t.pins,
  retired |-> t.retired, ord |-> t.ord, firstOrdinal |-> t.firstOrdinal,
  sample |-> t.sample, clock |-> t.clock]
Ready(terminal,owners,pins,cleaned) ==
  {i \in Ids : i \in terminal /\ i \notin owners /\
    (Mutation # "ReceiptWaitPin" \/ i \notin pins) /\
    (Mutation # "ReceiptWaitCleanup" \/ i \in cleaned)}
Neutral(t) == [t EXCEPT !.effectKind = "None", !.expected = {}, !.beforeRetired = {}, !.beforeCleaning = {}]
NewRetired(t) == t.retired \ s.retired
DuePinned(i) == i \in s.terminal /\ i \notin s.owners /\ i \in s.pins /\
  i \notin s.retired /\ s.ord[i] > 0 /\ s.clock - s.sample[i] >= 2
Observe(label,i,t) ==
  CASE Witness = "UnpinExpiry" ->
    IF s.wphase = 0 /\ label = "Enforce" /\ DuePinned(1) /\ NewRetired(t) = {2}
    THEN [t EXCEPT !.wphase = 1, !.wOrd = s.ord[1], !.wSample = s.sample[1]]
    ELSE IF s.wphase = 1 /\ label = "Unpin" /\ i = 1 /\ DuePinned(1) /\
            s.ord[1] = s.wOrd /\ s.sample[1] = s.wSample
    THEN [t EXCEPT !.wphase = 2]
    ELSE IF s.wphase = 2 /\ label = "Enforce" /\ 1 \in NewRetired(t) /\
            s.ord[1] = s.wOrd /\ s.sample[1] = s.wSample
    THEN [t EXCEPT !.reached = TRUE] ELSE t
  [] Witness = "ManualCleanupGap" ->
    IF s.wphase = 0 /\ label = "Manual" /\ i = 1 /\ ~C!PhysicallyReady(s,2)
    THEN [t EXCEPT !.wphase = 1]
    ELSE IF s.wphase = 1 /\ label = "Stamp" /\ i = 2 /\ 1 \in t.cleaning /\ 2 \in C!Eligible(t)
    THEN [t EXCEPT !.wphase = 2]
    ELSE IF s.wphase = 2 /\ label = "Enforce" /\ 1 \in t.cleaning /\
            s.cause[1] = "Manual" /\ 2 \in C!Eligible(s) /\ NewRetired(t) = {} /\ 2 \notin t.retired
    THEN [t EXCEPT !.reached = TRUE] ELSE t
  [] Witness = "CleanedReceipt" ->
    IF s.wphase = 0 /\ label = "Manual" /\ i = 1 /\ 1 \in t.receipt /\ 1 \in t.cleaning
    THEN [t EXCEPT !.wphase = 1]
    ELSE IF s.wphase = 1 /\ label = "Cleanup" /\ i = 1 /\ 1 \in t.receipt
    THEN [t EXCEPT !.reached = TRUE] ELSE t
  [] OTHER -> [t EXCEPT !.reached = @ \/
      (Witness = "TerminalOwnedSkip" /\ label = "Enforce" /\ 1 \in s.terminal /\ 1 \in s.owners /\
        1 \notin s.retired /\ NewRetired(t) = {2}) \/
      (Witness = "PinnedSkip" /\ label = "Enforce" /\ DuePinned(1) /\ NewRetired(t) = {2}) \/
      (Witness = "OldestVictim" /\ label = "Enforce" /\ Cardinality(C!Eligible(s)) = 2 /\
        NewRetired(t) = C!OverflowVictim(s,C!Eligible(s))) \/
      (Witness = "PinnedReceipt" /\ label \in {"Terminal","Return"} /\ 1 \in s.pins /\
        1 \notin s.receipt /\ 1 \in t.receipt /\ 1 \notin t.retired) \/
      (Witness = "ReceiptHeldCleanup" /\ label = "Manual" /\ i = 1 /\ 1 \in t.receipt /\
        1 \in t.cleaning /\ 1 \notin t.cleaned) \/
      (Witness = "ReverseSampleOrder" /\ t.sampleRank[1] = 1 /\ t.sampleRank[2] = 2 /\
        t.sample[1] < t.sample[2] /\ t.ord[1] = 2 /\ t.ord[2] = 1) \/
      (Witness = "CombinedAgeFirst" /\ label = "Enforce" /\ s.ord[1] = 1 /\ s.ord[2] = 2 /\
        C!Eligible(s) = Ids /\ C!Expired(s) = {2} /\ NewRetired(t) = {2} /\ 1 \notin t.retired)]
Emit(label,i,t) == Observe(label,i,IF label \in {"Enforce","Manual"} THEN t ELSE Neutral(t))
Init == s = [
  terminal |-> {}, owners |-> Ids, pins |-> {}, pinUsed |-> {}, unpinned |-> {},
  receipt |-> {}, sampled |-> {}, pending |-> {}, sample |-> [i \in Ids |-> 0],
  sampleRank |-> [i \in Ids |-> 0], samples |-> 0,
  ord |-> [i \in Ids |-> 0], firstOrdinal |-> [i \in Ids |-> 0], nextOrdinal |-> 0,
  retired |-> {}, cleaning |-> {}, cleaned |-> {}, cleanupCalls |-> [i \in Ids |-> 0],
  retiredAt |-> [i \in Ids |-> [terminal |-> FALSE, owned |-> FALSE, pinned |-> FALSE]],
  cause |-> [i \in Ids |-> "None"], clock |-> 0, swept |-> {}, enforceDue |-> FALSE,
  effectKind |-> "None", expected |-> {}, beforeRetired |-> {}, beforeCleaning |-> {},
  wphase |-> 0, wOrd |-> 0, wSample |-> 0, reached |-> FALSE]
Terminal(i) == /\ i \notin s.terminal
  /\ s' = Emit("Terminal",i,[s EXCEPT !.terminal = @ \cup {i},
    !.receipt = Ready(s.terminal \cup {i},s.owners,s.pins,s.cleaned)])
ReturnOwner(i) == /\ i \in s.owners
  /\ s' = Emit("Return",i,[s EXCEPT !.owners = @ \ {i},
    !.receipt = Ready(s.terminal,s.owners \ {i},s.pins,s.cleaned)])
Pin(i) == /\ i \notin s.retired /\ i \notin s.pinUsed
  /\ s' = Emit("Pin",i,[s EXCEPT !.pins = @ \cup {i}, !.pinUsed = @ \cup {i}])
Unpin(i) == /\ i \in s.pins
  /\ s' = Emit("Unpin",i,[s EXCEPT !.pins = @ \ {i}, !.unpinned = @ \cup {i}, !.enforceDue = TRUE,
    !.receipt = Ready(s.terminal,s.owners,s.pins \ {i},s.cleaned),
    !.ord[i] = IF Mutation = "RefreshOrdinal" /\ @ > 0 THEN s.nextOrdinal+1 ELSE @,
    !.nextOrdinal = IF Mutation = "RefreshOrdinal" /\ s.ord[i] > 0 THEN @+1 ELSE @])
SampleBegin(i) ==
  /\ i \in s.terminal /\ (i \notin s.owners \/ Mutation = "IgnorePhysical")
  /\ i \notin s.retired /\ i \notin s.sampled
  /\ s' = Emit("Sample",i,[s EXCEPT !.sampled = @ \cup {i}, !.pending = @ \cup {i},
    !.sample[i] = s.clock, !.sampleRank[i] = s.samples+1, !.samples = @+1])
CommitStamp(i) == /\ i \in s.pending
  /\ s' = Emit("Stamp",i,IF i \in s.retired
    THEN [s EXCEPT !.pending = @ \ {i}, !.enforceDue = TRUE]
    ELSE [s EXCEPT !.pending = @ \ {i}, !.enforceDue = TRUE,
      !.ord[i] = s.nextOrdinal+1, !.firstOrdinal[i] = s.nextOrdinal+1, !.nextOrdinal = @+1])
\* Count factors out irrelevant clock order; Age and Combined retain all four ticks.
AdvanceClock == /\ Policy # "Count" /\ s.clock < 3
  /\ s' = Emit("Clock",0,[s EXCEPT !.clock = @+1])
Sweep == /\ s.clock \notin s.swept
  /\ s' = Emit("Sweep",0,[s EXCEPT !.swept = @ \cup {s.clock}, !.enforceDue = TRUE])
ActualEligible == {i \in Ids : i \in s.terminal /\
  (i \notin s.owners \/ Mutation = "IgnorePhysical") /\
  (i \notin s.pins \/ Mutation = "IgnorePin") /\ i \notin s.retired /\ s.ord[i] > 0}
Oldest(units) == CHOOSE i \in units : \A j \in units : s.ord[i] <= s.ord[j]
Newest(units) == CHOOSE i \in units : \A j \in units : s.ord[i] >= s.ord[j]
CountVictim(units) == IF Cardinality(units) <= 1 THEN {}
  ELSE {IF Mutation = "NewestCount" THEN Newest(units) ELSE Oldest(units)}
AgeVictims(units) == {i \in units : s.clock - s.sample[i] >= 2}
Enforce == /\ s.enforceDue
  /\ LET aged == IF Policy \in {"Age","Combined"} THEN AgeVictims(ActualEligible) ELSE {}
         remaining == ActualEligible \ aged
         counted == IF Policy \in {"Count","Combined"} THEN CountVictim(remaining) ELSE {}
         countFirst == CountVictim(ActualEligible)
         selected == IF Policy = "Combined" /\ Mutation = "CountBeforeAge"
           THEN countFirst \cup AgeVictims(ActualEligible \ countFirst) ELSE aged \cup counted
     IN s' = Emit("Enforce",0,[s EXCEPT
       !.retired = IF Mutation = "DropRetirement" THEN @ ELSE @ \cup selected,
       !.cleaning = IF Mutation = "DropCleanupQueue" THEN @ ELSE @ \cup selected,
       !.retiredAt = [i \in Ids |-> IF i \in selected
         THEN [terminal |-> i \in s.terminal, owned |-> i \in s.owners, pinned |-> i \in s.pins]
         ELSE s.retiredAt[i]],
       !.cause = [i \in Ids |-> IF i \in selected THEN "Enforce" ELSE s.cause[i]],
       !.effectKind = "Enforce", !.expected = C!Expected(Cut(s),Policy),
       !.beforeRetired = s.retired, !.beforeCleaning = s.cleaning, !.enforceDue = FALSE])
ManualSelect(i) == /\ i \notin s.retired /\ i \in s.terminal /\ i \notin s.owners /\ i \notin s.pins
  /\ s' = Emit("Manual",i,[s EXCEPT !.retired = @ \cup {i}, !.cleaning = @ \cup {i},
    !.retiredAt[i] = [terminal |-> i \in s.terminal, owned |-> i \in s.owners, pinned |-> i \in s.pins],
    !.cause[i] = "Manual", !.effectKind = "Manual", !.expected = {i},
    !.beforeRetired = s.retired, !.beforeCleaning = s.cleaning])
Cleanup(i) == /\ i \in s.cleaning /\ s.cleanupCalls[i] < 3
  /\ s' = Emit("Cleanup",i,[s EXCEPT !.cleaning = IF Mutation = "DoubleCleanup" THEN @ ELSE @ \ {i},
    !.cleaned = @ \cup {i}, !.cleanupCalls[i] = @+1,
    !.receipt = IF Mutation = "ForgetReceipt" THEN @ \ {i}
      ELSE Ready(s.terminal,s.owners,s.pins,s.cleaned \cup {i})])
SampleAny == \E i \in Ids : SampleBegin(i)
StampAny == \E i \in Ids : CommitStamp(i)
CleanupAny == \E i \in Ids : Cleanup(i)
Internal == SampleAny \/ StampAny \/ Enforce
Quiescent == ~ENABLED Internal /\ UNCHANGED s
Next == Internal \/ AdvanceClock \/ Sweep \/
  (\E i \in Ids : Terminal(i) \/ ReturnOwner(i) \/ Pin(i) \/ Unpin(i) \/ ManualSelect(i) \/ Cleanup(i)) \/
  Quiescent
Spec == Init /\ [][Next]_s
TypeAndReachability ==
  /\ s.clock \in 0..3 /\ s.samples \in 0..2 /\ s.nextOrdinal \in 0..4
  /\ s.ord \in [Ids -> 0..4] /\ s.firstOrdinal \in [Ids -> 0..4]
  /\ s.sample \in [Ids -> 0..3] /\ s.sampleRank \in [Ids -> 0..2]
  /\ s.cleanupCalls \in [Ids -> 0..3] /\ s.enforceDue \in BOOLEAN /\ s.reached \in BOOLEAN
  /\ \A field \in {"terminal","owners","pins","pinUsed","unpinned","sampled","pending",
                    "receipt","retired","cleaning","cleaned"} : s[field] \subseteq Ids
  /\ (\A i \in s.pending : ENABLED CommitStamp(i))
  /\ (s.enforceDue => ENABLED Enforce)
  /\ (\A i \in s.cleaning : ENABLED Cleanup(i))
  /\ (\A i \in Ids : (i \in s.terminal /\ i \notin s.owners /\ i \notin s.retired /\ i \notin s.sampled)
      => ENABLED SampleBegin(i))
NoPrematureRetirement == C!NoPrematureRetirement(s)
SelectionEffects == C!SelectionEffects(s)
ReceiptReady == C!ReceiptReady(s)
OrdinalStable == C!OrdinalStable(s)
SingleCleanup == C!SingleCleanup(s)
CleanupOwnership == C!CleanupOwnership(s)
NotReached == ~s.reached
=============================================================================
