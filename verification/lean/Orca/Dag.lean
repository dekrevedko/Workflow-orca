import Std

namespace Orca.Dag

/-- A row lists the zero-based ordinals of the direct dependencies of its node. -/
private def shapeOk (deps : List (List Nat)) : Bool :=
  (List.range deps.length).all fun node =>
    let row := deps.getD node []
    decide row.Nodup && row.all fun parent =>
      decide (parent < deps.length ∧ parent ≠ node)

private def readyIn (deps : List (List Nat)) (remaining : List Nat) (node : Nat) : Bool :=
  (deps.getD node []).all fun parent => !remaining.contains parent

/-- Repeatedly remove a node whose dependencies have already been removed. -/
private def peel (deps : List (List Nat)) : Nat → List Nat → Option (List Nat)
  | _, [] => some []
  | 0, _ :: _ => none
  | fuel + 1, remaining@(_ :: _) => do
    let ready ← remaining.find? (readyIn deps remaining)
    let order ← peel deps fuel (remaining.erase ready)
    pure (ready :: order)

/-- Check that the position in the proposed order strictly increases on every edge. -/
private def respectsOrder (deps : List (List Nat)) (order : List Nat) : Bool :=
  (List.range deps.length).all fun node =>
    (deps.getD node []).all fun parent =>
      decide (order.idxOf parent < order.idxOf node)

/-- Validate the dependency rows and check the order produced by topological sorting. -/
def validate (deps : List (List Nat)) : Bool :=
  shapeOk deps &&
    match peel deps deps.length (List.range deps.length) with
    | none => false
    | some order => respectsOrder deps order

/-- Edges point from a dependency to the node that requires it. -/
def Edge (deps : List (List Nat)) (parent node : Nat) : Prop :=
  node < deps.length ∧ parent ∈ deps.getD node []

/-- The transitive closure of `Edge`, so every path has at least one edge. -/
inductive Path (deps : List (List Nat)) : Nat → Nat → Prop where
  | single {parent node} : Edge deps parent node → Path deps parent node
  | cons {start next finish} : Edge deps start next → Path deps next finish → Path deps start finish

/-- A graph is acyclic if it has no nonempty path from a node to itself. -/
def Acyclic (deps : List (List Nat)) : Prop :=
  ∀ node, ¬ Path deps node node

theorem valid_rows_of_validate {deps : List (List Nat)} (accepted : validate deps = true)
    {node : Nat} (inBounds : node < deps.length) :
    (deps.getD node []).Nodup ∧
      ∀ parent ∈ deps.getD node [], parent < deps.length ∧ parent ≠ node := by
  have shape := (Bool.and_eq_true_iff.mp accepted).1
  have row := List.all_eq_true.mp shape node (List.mem_range.mpr inBounds)
  have checks := Bool.and_eq_true_iff.mp row
  exact ⟨of_decide_eq_true checks.1, fun parent listed =>
    of_decide_eq_true (List.all_eq_true.mp checks.2 parent listed)⟩

/-- Acceptance gives a natural-number rank that strictly increases along each edge. -/
theorem rank_of_validate {deps : List (List Nat)} (accepted : validate deps = true) :
    ∃ rank : Nat → Nat, ∀ {parent node}, Edge deps parent node → rank parent < rank node := by
  have certificate := (Bool.and_eq_true_iff.mp accepted).2
  cases sorted : peel deps deps.length (List.range deps.length) with
  | none => simp [sorted] at certificate
  | some order =>
    simp only [sorted] at certificate
    refine ⟨fun node => order.idxOf node, ?_⟩
    intro parent node edge
    have row := List.all_eq_true.mp certificate node (List.mem_range.mpr edge.1)
    exact of_decide_eq_true (List.all_eq_true.mp row parent edge.2)

private theorem path_rank_increases {deps : List (List Nat)} {rank : Nat → Nat}
    (edgeRank : ∀ {parent node}, Edge deps parent node → rank parent < rank node)
    {start finish : Nat} (path : Path deps start finish) : rank start < rank finish := by
  induction path with
  | single edge => exact edgeRank edge
  | cons edge _ restRank => exact Nat.lt_trans (edgeRank edge) restRank

/-- Every graph accepted by the executable validator is acyclic. -/
theorem acyclic_of_validate {deps : List (List Nat)} (accepted : validate deps = true) :
    Acyclic deps := by
  obtain ⟨rank, edgeRank⟩ := rank_of_validate accepted
  intro node cycle
  exact Nat.lt_irrefl (rank node) (path_rank_increases edgeRank cycle)

private theorem ready_exists {deps : List (List Nat)} {rank : Nat → Nat}
    (edgeRank : ∀ {parent node}, Edge deps parent node → rank parent < rank node)
    {remaining : List Nat} (nonempty : remaining ≠ [])
    (bounded : ∀ node ∈ remaining, node < deps.length) :
    ∃ ready, remaining.find? (readyIn deps remaining) = some ready := by
  let least := remaining.minOn rank nonempty
  have leastMem : least ∈ remaining := List.minOn_mem
  have ready : readyIn deps remaining least = true := by
    apply List.all_eq_true.mpr
    intro parent listed
    simp only [Bool.not_eq_true', Bool.eq_false_iff]
    intro pending
    have lower := edgeRank ⟨bounded least leastMem, listed⟩
    have leastRank : rank least ≤ rank parent := List.apply_minOn_le_of_mem (List.contains_iff_mem.mp pending)
    exact (Nat.not_lt_of_ge leastRank) lower
  cases found : remaining.find? (readyIn deps remaining) with
  | none => exact False.elim (List.find?_eq_none.mp found least leastMem ready)
  | some ready => exact ⟨ready, rfl⟩

private theorem peel_orders {deps : List (List Nat)} {rank : Nat → Nat}
    (edgeRank : ∀ {parent node}, Edge deps parent node → rank parent < rank node)
    (fuel : Nat) (remaining : List Nat) (enough : remaining.length ≤ fuel)
    (bounded : ∀ node ∈ remaining, node < deps.length) :
    ∃ order, peel deps fuel remaining = some order ∧
      ∀ {parent node}, parent ∈ remaining → node ∈ remaining →
        Edge deps parent node → order.idxOf parent < order.idxOf node := by
  induction fuel generalizing remaining with
  | zero =>
    have empty : remaining = [] := List.length_eq_zero_iff.mp (Nat.eq_zero_of_le_zero enough)
    subst remaining
    exact ⟨[], rfl, fun parentMem => False.elim (List.not_mem_nil parentMem)⟩
  | succ fuel ih =>
    cases remaining with
    | nil => exact ⟨[], rfl, fun parentMem => False.elim (List.not_mem_nil parentMem)⟩
    | cons head tail =>
      obtain ⟨ready, found⟩ := ready_exists edgeRank (List.cons_ne_nil head tail) bounded
      have readyMem := List.mem_of_find?_eq_some found
      have shorter : ((head :: tail).erase ready).length ≤ fuel := by
        rw [List.length_erase_of_mem readyMem]
        simpa using enough
      have stillBounded : ∀ node ∈ (head :: tail).erase ready, node < deps.length :=
        fun node member => bounded node (List.mem_of_mem_erase member)
      obtain ⟨rest, sorted, restRanks⟩ := ih _ shorter stillBounded
      refine ⟨ready :: rest, ?_, ?_⟩
      · simp [peel, found, sorted]
      · intro parent node parentMem nodeMem edge
        have nodeNe : node ≠ ready := by
          intro same
          subst node
          have readyCheck : readyIn deps (head :: tail) ready = true := List.find?_some found
          have parentGone := List.all_eq_true.mp readyCheck parent edge.2
          rw [List.contains_iff_mem.mpr parentMem] at parentGone
          cases parentGone
        by_cases parentReady : parent = ready
        · subst parent
          simp [List.idxOf_cons, Ne.symm nodeNe]
        · have restRank := restRanks (List.mem_erase_of_ne parentReady |>.mpr parentMem)
            (List.mem_erase_of_ne nodeNe |>.mpr nodeMem) edge
          simpa [List.idxOf_cons, Ne.symm parentReady, Ne.symm nodeNe] using restRank

/-- A well-shaped graph with a strictly increasing edge rank is accepted. -/
theorem validate_of_rank {deps : List (List Nat)} {rank : Nat → Nat}
    (rows : ∀ node < deps.length, (deps.getD node []).Nodup ∧
      ∀ parent ∈ deps.getD node [], parent < deps.length ∧ parent ≠ node)
    (edgeRank : ∀ {parent node}, Edge deps parent node → rank parent < rank node) :
    validate deps = true := by
  have bounded : ∀ node ∈ List.range deps.length, node < deps.length :=
    fun _ member => List.mem_range.mp member
  obtain ⟨order, sorted, orderRanks⟩ :=
    peel_orders edgeRank deps.length (List.range deps.length) (by simp) bounded
  apply Bool.and_eq_true_iff.mpr
  constructor
  · apply List.all_eq_true.mpr
    intro node member
    have valid := rows node (bounded node member)
    exact Bool.and_eq_true_iff.mpr ⟨decide_eq_true valid.1,
      List.all_eq_true.mpr (fun parent listed => decide_eq_true (valid.2 parent listed))⟩
  · simp only [sorted]
    apply List.all_eq_true.mpr
    intro node member
    apply List.all_eq_true.mpr
    intro parent listed
    have valid := rows node (bounded node member)
    exact decide_eq_true (orderRanks (List.mem_range.mpr (valid.2 parent listed).1) member
      ⟨bounded node member, listed⟩)

private theorem path_extend {deps : List (List Nat)} {start parent node : Nat}
    (path : Path deps start parent) (edge : Edge deps parent node) : Path deps start node := by
  induction path with
  | single first => exact .cons first (.single edge)
  | cons first _ extend => exact .cons first (extend edge)

private theorem rank_of_acyclic {deps : List (List Nat)} (acyclic : Acyclic deps)
    (bounded : ∀ {parent node}, Edge deps parent node → parent < deps.length) :
    ∃ rank : Nat → Nat, ∀ {parent node}, Edge deps parent node → rank parent < rank node := by
  classical
  let ancestors (node : Nat) := (List.range deps.length).filter fun start =>
    decide (Path deps start node)
  have member {start node : Nat} :
      start ∈ ancestors node ↔ start < deps.length ∧ Path deps start node := by
    simp [ancestors]
  refine ⟨fun node => (ancestors node).length, ?_⟩
  intro parent node edge
  -- The child's ancestors contain the parent and all of the parent's ancestors.
  have subset : parent :: ancestors parent ⊆ ancestors node := by
    intro start included
    rcases List.mem_cons.mp included with same | inherited
    · subst start
      exact member.mpr ⟨bounded edge, .single edge⟩
    · obtain ⟨inRange, path⟩ := member.mp inherited
      exact member.mpr ⟨inRange, path_extend path edge⟩
  have parentAbsent : parent ∉ ancestors parent :=
    fun included => acyclic parent (member.mp included).2
  have ancestorsNodup : (ancestors parent).Nodup :=
    List.filter_sublist.nodup List.nodup_range
  have distinct : (parent :: ancestors parent).Nodup :=
    List.nodup_cons.mpr ⟨parentAbsent, ancestorsNodup⟩
  exact distinct.length_le_of_subset subset

/-- With valid dependency rows, the validator accepts exactly the acyclic graphs. -/
theorem validate_iff_acyclic {deps : List (List Nat)}
    (rows : ∀ node < deps.length, (deps.getD node []).Nodup ∧
      ∀ parent ∈ deps.getD node [], parent < deps.length ∧ parent ≠ node) :
    validate deps = true ↔ Acyclic deps := by
  refine ⟨acyclic_of_validate, ?_⟩
  intro acyclic
  have bounded {parent node : Nat} (edge : Edge deps parent node) : parent < deps.length :=
    ((rows node edge.1).2 parent edge.2).1
  obtain ⟨_, edgeRank⟩ := rank_of_acyclic acyclic bounded
  exact validate_of_rank rows edgeRank

/-- The complete acceptance criterion, including malformed dependency rows. -/
theorem validate_iff (deps : List (List Nat)) :
    validate deps = true ↔
      (∀ node < deps.length, (deps.getD node []).Nodup ∧
        ∀ parent ∈ deps.getD node [], parent < deps.length ∧ parent ≠ node) ∧
      Acyclic deps := by
  constructor
  · intro accepted
    exact ⟨fun _ bound => valid_rows_of_validate accepted bound, acyclic_of_validate accepted⟩
  · rintro ⟨rows, acyclic⟩
    exact (validate_iff_acyclic rows).mpr acyclic

end Orca.Dag
