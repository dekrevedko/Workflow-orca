import Std

namespace Orca.Scheduler

inductive NodeState where
  | pending | ready | startAuthorized | cancellationRequested
  | succeeded | failed | cancelled | dependencyBlocked
  deriving DecidableEq, Repr

inductive RunState where
  | running | cancellationRequested | succeeded | failed | cancelled | integrityFault
  deriving DecidableEq, Repr

def NodeState.code : NodeState → Nat
  | .pending => 0
  | .ready => 1
  | .startAuthorized => 2
  | .cancellationRequested => 3
  | .succeeded => 4
  | .failed => 5
  | .cancelled => 6
  | .dependencyBlocked => 7

def NodeState.ofCode : Int → Option NodeState
  | 0 => some .pending
  | 1 => some .ready
  | 2 => some .startAuthorized
  | 3 => some .cancellationRequested
  | 4 => some .succeeded
  | 5 => some .failed
  | 6 => some .cancelled
  | 7 => some .dependencyBlocked
  | _ => none

def RunState.code : RunState → Nat
  | .running => 0
  | .cancellationRequested => 1
  | .succeeded => 2
  | .failed => 3
  | .cancelled => 4
  | .integrityFault => 5

def RunState.ofCode : Int → Option RunState
  | 0 => some .running
  | 1 => some .cancellationRequested
  | 2 => some .succeeded
  | 3 => some .failed
  | 4 => some .cancelled
  | 5 => some .integrityFault
  | _ => none

def NodeState.occupiesSlot : NodeState → Bool
  | .startAuthorized | .cancellationRequested => true
  | _ => false

def occupied (nodes : List NodeState) : Nat := nodes.countP NodeState.occupiesSlot

def dependenciesSucceeded (deps : List (List Nat)) (nodes : List NodeState)
    (ordinal : Nat) : Bool :=
  (deps.getD ordinal []).all fun parent => decide (nodes[parent]? = some .succeeded)

def lowestReady (nodes : List NodeState) : Option Nat :=
  (List.range nodes.length).find? fun n => decide (nodes[n]? = some .ready)

/-- Scheduling a valid input consumes a slot. A prepared invalid mapping can be recorded even
when slots are full. The mapper checks the dependencies of the earliest Ready node. -/
def select (deps : List (List Nat)) (nodes : List NodeState) (run : RunState)
    (limit : Nat) (mappingInvalid : Bool) : Option Nat :=
  if run ≠ .running ∨ limit = 0 then none else
    match lowestReady nodes with
    | none => none
    | some ordinal =>
      if dependenciesSucceeded deps nodes ordinal && (mappingInvalid || decide (occupied nodes < limit))
      then some ordinal else none

private theorem find?_minimum {ordinals : List Nat} {eligible : Nat → Bool}
    (sorted : ordinals.Pairwise (· < ·)) {ordinal : Nat}
    (found : ordinals.find? eligible = some ordinal) :
    ∀ candidate ∈ ordinals, eligible candidate = true → ordinal ≤ candidate := by
  induction ordinals with
  | nil => simp at found
  | cons head tail ih =>
    have ⟨earlier, sortedTail⟩ := List.pairwise_cons.mp sorted
    by_cases accepted : eligible head = true
    · simp [accepted] at found
      subst ordinal
      intro candidate listed _
      rcases List.mem_cons.mp listed with same | rest
      · exact Nat.le_of_eq same.symm
      · exact Nat.le_of_lt (earlier _ rest)
    · simp [accepted] at found
      intro candidate listed qualifies
      rcases List.mem_cons.mp listed with same | rest
      · subst candidate
        exact False.elim (accepted qualifies)
      · exact ih sortedTail found candidate rest qualifies

/-- The search returns the minimum Ready ordinal, and every Ready ordinal is considered. -/
theorem lowestReady_iff {nodes : List NodeState} {ordinal : Nat} :
    lowestReady nodes = some ordinal ↔
      nodes[ordinal]? = some .ready ∧
      ∀ candidate < ordinal, nodes[candidate]? ≠ some .ready := by
  constructor
  · intro found
    have ready := @List.find?_some Nat (fun n => decide (nodes[n]? = some .ready)) ordinal _ found
    refine ⟨of_decide_eq_true ready, ?_⟩
    intro candidate lower ready
    have selectedInRange := List.mem_range.mp (List.mem_of_find?_eq_some found)
    have candidateMem := List.mem_range.mpr (Nat.lt_trans lower selectedInRange)
    have minimum := find?_minimum List.pairwise_lt_range found candidate candidateMem
      (decide_eq_true ready)
    exact Nat.not_lt_of_ge minimum lower
  · rintro ⟨ready, earlier⟩
    obtain ⟨inBounds, _⟩ := List.getElem?_eq_some_iff.mp ready
    have listed := List.mem_range.mpr inBounds
    cases found : lowestReady nodes with
    | none =>
      exact False.elim (List.find?_eq_none.mp found ordinal listed (decide_eq_true ready))
    | some chosen =>
      have minimum := find?_minimum List.pairwise_lt_range found ordinal listed
        (decide_eq_true ready)
      have chosenReady : nodes[chosen]? = some .ready :=
        of_decide_eq_true (@List.find?_some Nat
          (fun n => decide (nodes[n]? = some .ready)) chosen _ found)
      have eq : chosen = ordinal :=
        Nat.le_antisymm minimum (Nat.le_of_not_gt fun lower => earlier chosen lower chosenReady)
      exact congrArg some eq

theorem dependenciesSucceeded_iff {deps : List (List Nat)} {nodes : List NodeState}
    {ordinal : Nat} :
    dependenciesSucceeded deps nodes ordinal = true ↔
      ∀ parent ∈ deps.getD ordinal [], nodes[parent]? = some .succeeded := by
  simp [dependenciesSucceeded, List.all_eq_true]

/-- Characterizes both admission and every reason selection must stop. -/
theorem select_iff {deps : List (List Nat)} {nodes : List NodeState} {run : RunState}
    {limit ordinal : Nat} {mappingInvalid : Bool} :
    select deps nodes run limit mappingInvalid = some ordinal ↔
      run = .running ∧ 0 < limit ∧ nodes[ordinal]? = some .ready ∧
      (∀ candidate < ordinal, nodes[candidate]? ≠ some .ready) ∧
      (∀ parent ∈ deps.getD ordinal [], nodes[parent]? = some .succeeded) ∧
      (mappingInvalid = true ∨ occupied nodes < limit) := by
  by_cases running : run = .running
  · subst run
    cases limit with
    | zero => simp [select]
    | succ limit =>
      constructor
      · intro picked
        cases found : lowestReady nodes with
        | none => simp [select, found] at picked
        | some chosen =>
          by_cases condition : (dependenciesSucceeded deps nodes chosen &&
              (mappingInvalid || decide (occupied nodes < limit + 1))) = true
          · have same : chosen = ordinal := by simpa [select, found, condition] using picked
            subst chosen
            obtain ⟨ready, minimum⟩ := lowestReady_iff.mp found
            obtain ⟨depsReady, room⟩ := Bool.and_eq_true_iff.mp condition
            refine ⟨rfl, Nat.zero_lt_succ _, ready, minimum,
              dependenciesSucceeded_iff.mp depsReady, ?_⟩
            rcases Bool.or_eq_true_iff.mp room with invalid | available
            · exact Or.inl invalid
            · exact Or.inr (of_decide_eq_true available)
          · simp [select, found, condition] at picked
      · rintro ⟨_, _, ready, minimum, depsReady, room⟩
        have found := lowestReady_iff.mpr ⟨ready, minimum⟩
        have condition : (dependenciesSucceeded deps nodes ordinal &&
            (mappingInvalid || decide (occupied nodes < limit + 1))) = true :=
          Bool.and_eq_true_iff.mpr ⟨dependenciesSucceeded_iff.mpr depsReady,
            Bool.or_eq_true_iff.mpr (room.imp_right decide_eq_true)⟩
        simp [select, found, condition]
  · simp [select, running]

/-- There is a unique selected ordinal among all candidates satisfying the admission rules. -/
theorem selected_unique {deps : List (List Nat)} {nodes : List NodeState} {run : RunState}
    {limit first second : Nat} {mappingInvalid : Bool}
    (firstChoice : select deps nodes run limit mappingInvalid = some first)
    (secondChoice : select deps nodes run limit mappingInvalid = some second) :
    first = second := Option.some.inj (firstChoice.symm.trans secondChoice)

/-- Starting the selected node uses exactly one additional slot and respects the limit. -/
theorem authorize_respects_capacity {deps : List (List Nat)} {nodes : List NodeState}
    {run : RunState} {limit ordinal : Nat} (h : select deps nodes run limit false = some ordinal) :
    occupied (nodes.set ordinal .startAuthorized) = occupied nodes + 1 ∧
      occupied (nodes.set ordinal .startAuthorized) ≤ limit := by
  have selected := select_iff.mp h
  obtain ⟨bound, ready⟩ := List.getElem?_eq_some_iff.mp selected.2.2.1
  have added : occupied (nodes.set ordinal .startAuthorized) = occupied nodes + 1 := by
    simp [occupied, List.countP_set bound, ready, NodeState.occupiesSlot]
  have below : occupied nodes < limit := by
    simpa using selected.2.2.2.2.2
  exact ⟨added, added ▸ below⟩

theorem cancellation_stops_selection (deps : List (List Nat)) (nodes : List NodeState)
    (limit : Nat) (mappingInvalid : Bool) :
    select deps nodes .cancellationRequested limit mappingInvalid = none := by
  simp [select]

/-- A prepared mapping, including a failure, belongs to one specific ordinal.
    Its invalid flag cannot transfer to a newly ready lower ordinal. -/
def admitPrepared (deps : List (List Nat)) (nodes : List NodeState) (run : RunState)
    (limit candidate : Nat) (invalid : Bool) : Bool :=
  decide (select deps nodes run limit invalid = some candidate)

theorem stale_preparation_rejected {deps : List (List Nat)} {nodes : List NodeState}
    {run : RunState} {limit candidate lower : Nat} (invalid : Bool)
    (earlier : lower < candidate) (ready : nodes[lower]? = some .ready) :
    admitPrepared deps nodes run limit candidate invalid = false := by
  apply decide_eq_false
  exact fun selected => (select_iff.mp selected).2.2.2.1 lower earlier ready

#guard !admitPrepared [[], [], []] [.ready, .ready, .startAuthorized] .running 1 1 true
#guard !admitPrepared [[], [], []] [.ready, .ready, .startAuthorized] .running 1 0 false
#guard admitPrepared [[], [], []] [.ready, .ready, .startAuthorized] .running 1 0 true

/-- Decode a flattened list of counted dependency rows and return the remaining input. -/
def parseRows : Nat → List Int → Option (List (List Nat) × List Int)
  | 0, rest => some ([], rest)
  | count + 1, len :: rest => do
    if len < 0 ∨ rest.length < len.toNat then none else
      let row ← (rest.take len.toNat).mapM fun parent =>
        if parent < 0 then none else some parent.toNat
      let (rows, suffix) ← parseRows count (rest.drop len.toNat)
      pure (row :: rows, suffix)
  | _ + 1, [] => none

private def checkInput : List Int → Option Nat
  | runCode :: limit :: mappingCode :: count :: rest => do
    if limit < 0 ∨ count < 0 ∨ rest.length < count.toNat then none else
      let run ← RunState.ofCode runCode
      let mappingInvalid ← match mappingCode with
        | 0 => some false
        | 1 => some true
        | _ => none
      let nodes ← (rest.take count.toNat).mapM NodeState.ofCode
      let (rows, suffix) ← parseRows count.toNat (rest.drop count.toNat)
      if suffix.isEmpty then select rows nodes run limit.toNat mappingInvalid else none
  | _ => none

def check (input : List Int) : List Int :=
  [match checkInput input with | some ordinal => Int.ofNat ordinal | none => -1]

#guard select [[], [], []] [.startAuthorized, .ready, .ready] .running 2 false == some 1
#guard select [[], [], []] [.startAuthorized, .ready, .ready] .running 1 false == none
#guard select [[], [], []] [.startAuthorized, .ready, .ready] .running 1 true == some 1
#guard select [[], [], []] [.cancellationRequested, .cancelled, .cancelled]
  .cancellationRequested 2 true == none
#guard select [[1], [], []] [.ready, .pending, .ready] .running 2 false == none

end Orca.Scheduler
