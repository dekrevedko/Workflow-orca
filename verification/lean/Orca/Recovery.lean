import Orca.Dag
import Orca.Scheduler

namespace Orca.Recovery

open Orca.Scheduler

def live : NodeState → Bool
  | .pending | .ready | .startAuthorized | .cancellationRequested => true
  | _ => false

def terminalRun : RunState → Bool
  | .succeeded | .failed | .cancelled => true
  | _ => false

def beforeCancellation : NodeState → Bool
  | .pending | .ready | .startAuthorized => true
  | _ => false

private def unstarted : NodeState → Bool
  | .pending | .ready => true
  | _ => false

private def afterCancellation : NodeState → Bool
  | .cancelled | .cancellationRequested => true
  | _ => false

inductive ChildOutcome where
  | succeeded | failed | cancelled
  deriving DecidableEq, Repr

def ChildOutcome.nodeState : ChildOutcome → NodeState
  | .succeeded => .succeeded
  | .failed => .failed
  | .cancelled => .cancelled

inductive Event where
  | created
  | inputAdmitted (ordinal : Nat)
  | mappingFailed (ordinal : Nat)
  | childJoined (ordinal : Nat) (outcome : ChildOutcome)
  | cancellationRequested
  | terminal
  | integrityFaulted
  | poisonReconciled
  deriving DecidableEq, Repr

structure Record where
  runId : Nat
  version : Nat
  timestamp : Int
  event : Event
  deriving DecidableEq, Repr

structure Snapshot where
  runId : Nat
  version : Nat
  createdAt : Int
  updatedAt : Int
  deps : List (List Nat)
  state : RunState
  nodes : List NodeState
  deriving DecidableEq, Repr

private def mapNodes (f : Nat → NodeState → NodeState) (nodes : List NodeState) :
    List NodeState :=
  nodes.zipIdx.map fun (state, ordinal) => f ordinal state

private def cancelNode : NodeState → NodeState
  | .pending | .ready => .cancelled
  | .startAuthorized => .cancellationRequested
  | state => state

private def readyNodes (deps : List (List Nat)) (nodes : List NodeState) : List NodeState :=
  mapNodes (fun ordinal state =>
    if state = .pending ∧ dependenciesSucceeded deps nodes ordinal = true then .ready else state)
    nodes

/-- After k rounds, every ordinal reached in at most k dependency edges has been marked.
A valid graph of n nodes has no dependency path of n or more edges. -/
private def reachable (deps : List (List Nat)) (root : Nat) : Nat → List Nat
  | 0 => [root]
  | depth + 1 =>
    let reached := reachable deps root depth
    (List.range deps.length).filter fun ordinal =>
      reached.contains ordinal || (deps.getD ordinal []).any reached.contains

private def blockNodes (deps : List (List Nat)) (root : Nat) (nodes : List NodeState) :
    List NodeState :=
  let reached := reachable deps root deps.length
  mapNodes (fun ordinal state =>
    if reached.contains ordinal && unstarted state then .dependencyBlocked else state) nodes

def terminalState (run : RunState) (nodes : List NodeState) : RunState :=
  if run = .cancellationRequested then .cancelled else
    if nodes.all (fun node => decide (node = .succeeded)) then .succeeded else .failed

private def businessTransition (before : Snapshot) : Event → Option (RunState × List NodeState)
  | .created => none
  | .inputAdmitted ordinal =>
    if before.state = .running ∧ lowestReady before.nodes = some ordinal then
      some (before.state, before.nodes.set ordinal .startAuthorized)
    else none
  | .mappingFailed ordinal =>
    if before.state = .running ∧ before.nodes[ordinal]? = some .ready then
      some (before.state, blockNodes before.deps ordinal (before.nodes.set ordinal .failed))
    else none
  | .childJoined ordinal outcome =>
    if (before.nodes[ordinal]? = some .startAuthorized ∨
        before.nodes[ordinal]? = some .cancellationRequested) ∧
        (outcome ≠ .cancelled ∨ before.state = .cancellationRequested) then
      let joined := before.nodes.set ordinal outcome.nodeState
      let closed :=
        if before.state = .cancellationRequested then joined
        else if outcome = .succeeded then readyNodes before.deps joined
        else blockNodes before.deps ordinal joined
      some (before.state, closed)
    else none
  | .cancellationRequested =>
    -- The reducer checks Running inside the loop over changed nodes.
    -- The host separately suppresses duplicate and faulted cancellation commands.
    if before.state = .running ∨ before.nodes.any beforeCancellation = false then
      some (.cancellationRequested, before.nodes.map cancelNode)
    else none
  | .terminal =>
    if before.nodes.all (fun node => !(live node)) then
      some (terminalState before.state before.nodes, before.nodes)
    else none
  | .integrityFaulted => some (.integrityFault, before.nodes)
  | .poisonReconciled =>
    if before.state = .integrityFault then
      some (if before.nodes.any afterCancellation then .cancellationRequested else .running,
        before.nodes)
    else none

/-- Business-state projection of a canonical reducer record. Derived node changes are computed
from its kind and authored ordinal. Operation identity, payloads and provider fences belong
to the surrounding durable protocol. -/
def apply (deps : List (List Nat)) (before : Option Snapshot) (record : Record) :
    Option (Option Snapshot) :=
  match before with
  | none =>
    if record.runId ≠ 0 ∧ record.version = 1 ∧ record.event = .created ∧ Orca.Dag.validate deps then
      some (some ⟨record.runId, record.version, record.timestamp, record.timestamp, deps, .running,
        deps.map (fun row => if row.isEmpty then .ready else .pending)⟩)
    else none
  | some snapshot => do
    if record.runId = snapshot.runId ∧ record.version = snapshot.version + 1 ∧
        snapshot.updatedAt ≤ record.timestamp ∧ terminalRun snapshot.state = false then
      let (state, nodes) ← businessTransition snapshot record.event
      pure (some { snapshot with version := record.version, updatedAt := record.timestamp, state, nodes })
    else none

/-- The outer option distinguishes rejection from the accepted empty stream. -/
def replayFrom (deps : List (List Nat)) (checkpoint : Option Snapshot) (records : List Record) :
    Option (Option Snapshot) :=
  records.foldlM (apply deps) checkpoint

def replay (deps : List (List Nat)) (records : List Record) : Option (Option Snapshot) :=
  replayFrom deps none records

def recover (deps : List (List Nat)) (committed suffix : List Record) : Option (Option Snapshot) :=
  (replay deps committed).bind fun checkpoint => replayFrom deps checkpoint suffix

/-- Checkpointing at any record boundary gives the same result as uninterrupted replay,
including rejection of an invalid prefix or suffix. -/
theorem recover_eq_replay (deps : List (List Nat)) (committed suffix : List Record) :
    recover deps committed suffix = replay deps (committed ++ suffix) := by
  simp only [recover, replay, replayFrom, List.foldlM_append]
  rfl

/-- With a valid mapping and current coordinates, selection authorizes exactly one
    additional slot and produces a record accepted by the replay reducer. -/
theorem selected_admission {s : Snapshot} {ordinal limit : Nat}
    (picked : select s.deps s.nodes s.state limit false = some ordinal) :
    let record : Record := ⟨s.runId, s.version + 1, s.updatedAt, .inputAdmitted ordinal⟩
    let next := {s with version := s.version + 1, nodes := s.nodes.set ordinal .startAuthorized}
    apply s.deps (some s) record = some (some next) ∧
      occupied next.nodes = occupied s.nodes + 1 ∧ occupied next.nodes ≤ limit := by
  obtain ⟨running, _, ready, earlier, _, _⟩ := select_iff.mp picked
  have first := lowestReady_iff.mpr ⟨ready, earlier⟩
  refine ⟨?_, authorize_respects_capacity picked⟩
  simp [apply, businessTransition, running, terminalRun, first]

/-- A prepared higher ordinal becomes inadmissible as soon as a lower node is ready. -/
theorem lower_ready_blocks_admission {s : Snapshot} {lower ordinal : Nat}
    (lt : lower < ordinal) (ready : s.nodes[lower]? = some .ready)
    (r : Record) (event : r.event = .inputAdmitted ordinal) :
    apply s.deps (some s) r = none := by
  have blocked : lowestReady s.nodes ≠ some ordinal :=
    fun h => (lowestReady_iff.mp h).2 lower lt ready
  simp [apply, event, businessTransition, blocked]

private theorem continued {deps : List (List Nat)} {before after : Snapshot} {record : Record}
    (accepted : apply deps (some before) record = some (some after)) :
    record.runId = before.runId ∧ record.version = before.version + 1 ∧
    before.updatedAt ≤ record.timestamp ∧ terminalRun before.state = false ∧
    after.runId = before.runId ∧ after.version = record.version ∧
    after.createdAt = before.createdAt ∧ after.updatedAt = record.timestamp ∧
    after.deps = before.deps ∧
    businessTransition before record.event = some (after.state, after.nodes) := by
  simp only [apply] at accepted
  split at accepted
  · rename_i coordinates
    obtain ⟨identity, version, time, nonterminal⟩ := coordinates
    cases stepped : businessTransition before record.event with
    | none => simp [stepped] at accepted
    | some result =>
      obtain ⟨state, nodes⟩ := result
      simp [stepped] at accepted
      subst after
      exact ⟨identity, version, time, nonterminal, rfl, rfl, rfl, rfl, rfl, rfl⟩
  · simp at accepted

theorem continued_coordinates {deps : List (List Nat)} {before after : Snapshot} {record : Record}
    (accepted : apply deps (some before) record = some (some after)) :
    after.runId = before.runId ∧ after.version = before.version + 1 ∧
    after.createdAt = before.createdAt ∧ before.updatedAt ≤ after.updatedAt ∧
    after.deps = before.deps := by
  obtain ⟨_, version, time, _, identity, version', created, updated, deps', _⟩ := continued accepted
  exact ⟨identity, version'.trans version, created, updated ▸ time, deps'⟩

/-- Reapplying a committed record at the reconstructed head is a stale-version error. -/
theorem repeated_record_rejected {deps : List (List Nat)} {before after : Snapshot}
    {record : Record} (accepted : apply deps (some before) record = some (some after)) :
    apply deps (some after) record = none := by
  obtain ⟨_, _, _, _, _, version, _, _, _, _⟩ := continued accepted
  simp [apply, version, Nat.succ_ne_self]

/-- A terminal head rejects any additional record. -/
theorem terminal_barrier (deps : List (List Nat)) (snapshot : Snapshot) (record : Record)
    (terminal : terminalRun snapshot.state = true) :
    apply deps (some snapshot) record = none := by
  simp [apply, terminal]

private theorem started {deps : List (List Nat)} {after : Snapshot} {record : Record}
    (accepted : apply deps none record = some (some after)) :
    record.event = .created ∧ record.runId ≠ 0 ∧ after.version = 1 ∧
    after.deps = deps ∧ after.nodes.length = deps.length ∧
    after.state = .running ∧ Orca.Dag.validate deps = true := by
  simp only [apply] at accepted
  split at accepted
  · rename_i valid
    obtain ⟨identity, version, created, graph⟩ := valid
    simp at accepted
    subst after
    exact ⟨created, identity, version, rfl, List.length_map _, rfl, graph⟩
  · simp at accepted

private theorem step_has_snapshot {deps : List (List Nat)} {before result : Option Snapshot}
    {record : Record} (accepted : apply deps before record = some result) :
    ∃ after, result = some after := by
  cases before with
  | none =>
    simp only [apply] at accepted
    split at accepted
    · exact ⟨_, (Option.some.inj accepted).symm⟩
    · simp at accepted
  | some before =>
    simp only [apply] at accepted
    split at accepted
    · cases h : businessTransition before record.event with
      | none => simp [h] at accepted
      | some business =>
        obtain ⟨state, nodes⟩ := business
        simp [h] at accepted
        simp [← accepted]
    · simp at accepted

private theorem replayFrom_cons (deps : List (List Nat)) (checkpoint : Option Snapshot)
    (record : Record) (records : List Record) :
    replayFrom deps checkpoint (record :: records) =
      (apply deps checkpoint record).bind fun next => replayFrom deps next records := by
  rfl

private theorem replayFrom_snapshot_coordinates {deps : List (List Nat)} {before after : Snapshot}
    {records : List Record} (accepted : replayFrom deps (some before) records = some (some after)) :
    after.runId = before.runId ∧ after.version = before.version + records.length ∧
    after.createdAt = before.createdAt ∧ before.updatedAt ≤ after.updatedAt ∧
    after.deps = before.deps := by
  induction records generalizing before with
  | nil =>
    have same : before = after := by simpa [replayFrom] using accepted
    subst after
    simp
  | cons record rest ih =>
    rw [replayFrom_cons] at accepted
    cases step : apply deps (some before) record with
    | none => simp [step] at accepted
    | some result =>
      obtain ⟨checkpoint, rfl⟩ := step_has_snapshot step
      obtain ⟨identity, version, created, time, graph⟩ := continued_coordinates step
      obtain ⟨identity', version', created', time', graph'⟩ := ih (by simpa [step] using accepted)
      refine ⟨identity'.trans identity, ?_, created'.trans created,
        Int.le_trans time time', graph'.trans graph⟩
      simp [version', version, Nat.add_comm, Nat.add_left_comm]

/-- An accepted nonempty stream begins with creation and advances its version once per record. -/
theorem replay_coordinates {deps : List (List Nat)} {records : List Record} {after : Snapshot}
    (accepted : replay deps records = some (some after)) :
    (∃ first rest, records = first :: rest ∧ first.event = .created ∧ first.runId ≠ 0) ∧
    after.version = records.length ∧ after.deps = deps ∧ Orca.Dag.validate deps = true := by
  cases records with
  | nil => simp [replay, replayFrom] at accepted
  | cons first rest =>
    rw [replay, replayFrom_cons] at accepted
    cases step : apply deps none first with
    | none => simp [step] at accepted
    | some result =>
      obtain ⟨checkpoint, rfl⟩ := step_has_snapshot step
      obtain ⟨created, id, version, graph, _, _, valid⟩ := started step
      obtain ⟨_, version', _, _, graph'⟩ := replayFrom_snapshot_coordinates (by simpa [step] using accepted)
      exact ⟨⟨first, rest, rfl, created, id⟩, by simp [version', version, Nat.add_comm],
        graph'.trans graph, valid⟩

private theorem mapNodes_getElem? (f : Nat → NodeState → NodeState)
    (nodes : List NodeState) (ordinal : Nat) :
    (mapNodes f nodes)[ordinal]? = nodes[ordinal]?.map (f ordinal) := by
  rw [mapNodes, List.getElem?_map, List.getElem?_zipIdx]
  cases nodes[ordinal]? <;> simp

private theorem ready_preserves_terminal {deps : List (List Nat)} {nodes : List NodeState}
    {ordinal : Nat} {node : NodeState} (saved : nodes[ordinal]? = some node)
    (isTerminal : live node = false) :
    (readyNodes deps nodes)[ordinal]? = some node := by
  rw [readyNodes, mapNodes_getElem?, saved]
  cases node <;> simp_all [live]

private theorem block_preserves_terminal {deps : List (List Nat)} {nodes : List NodeState}
    {root ordinal : Nat} {node : NodeState} (saved : nodes[ordinal]? = some node)
    (isTerminal : live node = false) :
    (blockNodes deps root nodes)[ordinal]? = some node := by
  rw [blockNodes, mapNodes_getElem?, saved]
  cases node <;> simp_all [live, unstarted]

private theorem set_preserves_terminal {nodes : List NodeState} {ordinal target : Nat}
    {node old replacement : NodeState} (saved : nodes[ordinal]? = some node)
    (isTerminal : live node = false) (oldAt : nodes[target]? = some old) (isLive : live old = true) :
    (nodes.set target replacement)[ordinal]? = some node := by
  have distinct : target ≠ ordinal := by
    intro same
    subst target
    have eq := Option.some.inj (oldAt.symm.trans saved)
    subst old
    simp_all
  exact (List.getElem?_set_ne distinct).trans saved

private theorem business_preserves_terminal {before : Snapshot} {event : Event}
    {state : RunState} {nodes : List NodeState}
    (applied : businessTransition before event = some (state, nodes))
    {ordinal : Nat} {node : NodeState} (saved : before.nodes[ordinal]? = some node)
    (isTerminal : live node = false) : nodes[ordinal]? = some node := by
  cases event with
  | created => simp [businessTransition] at applied
  | inputAdmitted target =>
    simp only [businessTransition] at applied
    split at applied
    · rename_i admissible
      simp at applied
      obtain ⟨_, rfl⟩ := applied
      exact set_preserves_terminal saved isTerminal (lowestReady_iff.mp admissible.2).1 rfl
    · simp at applied
  | mappingFailed target =>
    simp only [businessTransition] at applied
    split at applied
    · rename_i admissible
      simp at applied
      obtain ⟨_, rfl⟩ := applied
      exact block_preserves_terminal (set_preserves_terminal saved isTerminal admissible.2 rfl) isTerminal
    · simp at applied
  | childJoined target outcome =>
    simp only [businessTransition] at applied
    split at applied
    · rename_i admissible
      simp at applied
      obtain ⟨_, rfl⟩ := applied
      have retained : (before.nodes.set target outcome.nodeState)[ordinal]? = some node := by
        rcases admissible.1 with started | cancelling
        · exact set_preserves_terminal saved isTerminal started rfl
        · exact set_preserves_terminal saved isTerminal cancelling rfl
      split
      · exact retained
      · split
        · exact ready_preserves_terminal retained isTerminal
        · exact block_preserves_terminal retained isTerminal
    · simp at applied
  | cancellationRequested =>
    simp only [businessTransition] at applied
    split at applied
    · simp at applied
      obtain ⟨_, rfl⟩ := applied
      rw [List.getElem?_map, saved]
      cases node <;> simp_all [live, cancelNode]
    · simp at applied
  | terminal =>
    simp only [businessTransition] at applied
    split at applied
    · simp_all
    · simp at applied
  | integrityFaulted => simp_all [businessTransition]
  | poisonReconciled =>
    simp only [businessTransition] at applied
    split at applied
    · simp_all
    · simp at applied

/-- Once a node reaches a terminal status, subsequent accepted records preserve that status. -/
theorem replay_preserves_terminal_node {deps : List (List Nat)} {before after : Snapshot}
    {records : List Record} (accepted : replayFrom deps (some before) records = some (some after))
    {ordinal : Nat} {node : NodeState} (saved : before.nodes[ordinal]? = some node)
    (isTerminal : live node = false) : after.nodes[ordinal]? = some node := by
  induction records generalizing before with
  | nil =>
    have same : before = after := by simpa [replayFrom] using accepted
    simpa [← same] using saved
  | cons record rest ih =>
    rw [replayFrom_cons] at accepted
    cases step : apply deps (some before) record with
    | none => simp [step] at accepted
    | some result =>
      obtain ⟨checkpoint, rfl⟩ := step_has_snapshot step
      obtain ⟨_, _, _, _, _, _, _, _, _, business⟩ := continued step
      exact ih (by simpa [step] using accepted) (business_preserves_terminal business saved isTerminal)


@[simp] private theorem readyNodes_length (deps : List (List Nat)) (nodes : List NodeState) :
    (readyNodes deps nodes).length = nodes.length := by
  simp [readyNodes, mapNodes]

@[simp] private theorem blockNodes_length (deps : List (List Nat)) (root : Nat)
    (nodes : List NodeState) : (blockNodes deps root nodes).length = nodes.length := by
  simp [blockNodes, mapNodes]

private theorem business_invariants {before : Snapshot} {event : Event}
    {state : RunState} {nodes : List NodeState}
    (applied : businessTransition before event = some (state, nodes))
    (active : terminalRun before.state = false) :
    nodes.length = before.nodes.length ∧
    (terminalRun state = true → ∀ node ∈ nodes, live node = false) := by
  cases event with
  | created => simp [businessTransition] at applied
  | inputAdmitted ordinal =>
    simp only [businessTransition] at applied
    split at applied
    · simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      simp [active]
    · simp at applied
  | mappingFailed ordinal =>
    simp only [businessTransition] at applied
    split at applied
    · simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      simp [active]
    · simp at applied
  | childJoined ordinal outcome =>
    simp only [businessTransition] at applied
    split at applied
    · simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      refine ⟨?_, by simp [active]⟩
      split
      · simp
      · split <;> simp
    · simp at applied
  | cancellationRequested =>
    simp only [businessTransition] at applied
    split at applied
    · simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      simp [terminalRun]
    · simp at applied
  | terminal =>
    simp only [businessTransition] at applied
    split at applied
    · rename_i noLive
      simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      refine ⟨rfl, ?_⟩
      intro _ node member
      simpa using List.all_eq_true.mp noLive node member
    · simp at applied
  | integrityFaulted =>
    simp only [businessTransition, Option.some.injEq, Prod.mk.injEq] at applied
    obtain ⟨rfl, rfl⟩ := applied
    simp [terminalRun]
  | poisonReconciled =>
    simp only [businessTransition] at applied
    split at applied
    · simp only [Option.some.injEq, Prod.mk.injEq] at applied
      obtain ⟨rfl, rfl⟩ := applied
      refine ⟨rfl, ?_⟩
      split <;> simp [terminalRun]
    · simp at applied

private def WellFormed (deps : List (List Nat)) (snapshot : Snapshot) : Prop :=
  snapshot.deps = deps ∧ snapshot.nodes.length = deps.length ∧
    (terminalRun snapshot.state = true → ∀ node ∈ snapshot.nodes, live node = false)

private theorem apply_preserves_wellFormed {deps : List (List Nat)} {before : Option Snapshot}
    {record : Record} {after : Snapshot} (accepted : apply deps before record = some (some after))
    (invariant : ∀ snapshot, before = some snapshot → WellFormed deps snapshot) :
    WellFormed deps after := by
  cases before with
  | none =>
    obtain ⟨_, _, _, graph, inventory, phase, _⟩ := started accepted
    exact ⟨graph, inventory, by simp [phase, terminalRun]⟩
  | some before =>
    obtain ⟨_, _, _, active, _, _, _, _, graph, transition⟩ := continued accepted
    obtain ⟨inventory, terminal⟩ := business_invariants transition active
    obtain ⟨sameGraph, previousInventory, _⟩ := invariant before rfl
    exact ⟨graph.trans sameGraph, inventory.trans previousInventory, terminal⟩

private theorem replayFrom_wellFormed {deps : List (List Nat)} {before : Option Snapshot}
    {records : List Record} {after : Snapshot}
    (accepted : replayFrom deps before records = some (some after))
    (invariant : ∀ snapshot, before = some snapshot → WellFormed deps snapshot) :
    WellFormed deps after := by
  induction records generalizing before with
  | nil => exact invariant after (by simpa [replayFrom] using accepted)
  | cons record rest ih =>
    rw [replayFrom_cons] at accepted
    cases step : apply deps before record with
    | none => simp [step] at accepted
    | some result =>
      obtain ⟨checkpoint, rfl⟩ := step_has_snapshot step
      apply ih (by simpa [step] using accepted)
      intro snapshot same
      obtain rfl := Option.some.inj same
      exact apply_preserves_wellFormed step invariant

/-- Every reconstructed snapshot retains the graph's node inventory. A terminal run has no
pending, ready, authorized or cancellation-requested child work. -/
theorem replay_state_invariants {deps : List (List Nat)} {records : List Record} {after : Snapshot}
    (accepted : replay deps records = some (some after)) :
    after.nodes.length = deps.length ∧
    (terminalRun after.state = true → ∀ node ∈ after.nodes, live node = false) :=
  (replayFrom_wellFormed accepted (by simp)).2

/-- The cancellation record atomically removes all pending, ready and start-authorized work. -/
theorem cancellation_is_barrier {deps : List (List Nat)} {before after : Snapshot}
    {record : Record} (event : record.event = .cancellationRequested)
    (accepted : apply deps (some before) record = some (some after)) :
    after.state = .cancellationRequested ∧
    ∀ node ∈ after.nodes, beforeCancellation node = false := by
  obtain ⟨_, _, _, _, _, _, _, _, _, business⟩ := continued accepted
  simp only [event, businessTransition] at business
  split at business
  · simp only [Option.some.injEq, Prod.mk.injEq] at business
    obtain ⟨state, nodes⟩ := business
    refine ⟨state.symm, ?_⟩
    rw [← nodes]
    intro node included
    obtain ⟨old, _, rfl⟩ := List.mem_map.mp included
    cases old <;> rfl
  · simp at business

/-- A join while cancelling changes only the named node and retains the cancellation phase. -/
theorem cancelling_join_only_updates_child {deps : List (List Nat)} {before after : Snapshot}
    {record : Record} {ordinal : Nat} {outcome : ChildOutcome}
    (cancelling : before.state = .cancellationRequested)
    (event : record.event = .childJoined ordinal outcome)
    (accepted : apply deps (some before) record = some (some after)) :
    after.state = .cancellationRequested ∧
    after.nodes = before.nodes.set ordinal outcome.nodeState := by
  obtain ⟨_, _, _, _, _, _, _, _, _, business⟩ := continued accepted
  simp only [event, businessTransition, cancelling, ite_true] at business
  split at business
  · simp only [Option.some.injEq, Prod.mk.injEq] at business
    exact ⟨business.1.symm, business.2.symm⟩
  · simp at business

/-- The success classification implies every recovered node succeeded. -/
theorem terminal_success_requires_all_succeeded {deps : List (List Nat)} {before after : Snapshot}
    {record : Record} (event : record.event = .terminal)
    (accepted : apply deps (some before) record = some (some after))
    (successful : after.state = .succeeded) :
    ∀ node ∈ after.nodes, node = .succeeded := by
  obtain ⟨_, _, _, _, _, _, _, _, _, business⟩ := continued accepted
  simp only [event, businessTransition, successful] at business
  split at business
  · simp only [Option.some.injEq, Prod.mk.injEq] at business
    obtain ⟨phase, inventory⟩ := business
    unfold terminalState at phase
    split at phase
    · contradiction
    · split at phase
      · rename_i allSucceeded
        rw [← inventory]
        intro node member
        exact of_decide_eq_true (List.all_eq_true.mp allSucceeded node member)
      · contradiction
  · simp at business


/-- A second barrier at the next version is a valid reducer record exactly when
    it has no work to change. This is distinct from retrying the same version. -/
theorem repeated_barrier_iff (s : Snapshot) (h : s.state = .cancellationRequested) :
    apply s.deps (some s) ⟨s.runId, s.version + 1, s.updatedAt, .cancellationRequested⟩ ≠ none ↔
      s.nodes.any beforeCancellation = false := by
  simp [apply, h, terminalRun, businessTransition]

private def parseEvent (kind arg : Int) : Option Event :=
  match kind with
  | 0 => some .created
  | 1 => if arg < 0 then none else some (.inputAdmitted arg.toNat)
  | 2 => if arg < 0 then none else some (.mappingFailed arg.toNat)
  | 3 => if arg < 0 then none else
    let ordinal := arg.toNat / 3
    let outcome := match arg.toNat % 3 with
      | 0 => ChildOutcome.succeeded
      | 1 => .failed
      | _ => .cancelled
    some (.childJoined ordinal outcome)
  | 4 => some .cancellationRequested
  | 5 => some .terminal
  | 6 => some .integrityFaulted
  | 7 => some .poisonReconciled
  | _ => none

private def parseRecords : List Int → Option (List Record)
  | [] => some []
  | runId :: version :: timestamp :: kind :: arg :: rest => do
    if runId < 0 ∨ version < 0 then none else
      let event ← parseEvent kind arg
      let suffix ← parseRecords rest
      pure (⟨runId.toNat, version.toNat, timestamp, event⟩ :: suffix)
  | _ => none

private def checkInput : List Int → Option (Option Snapshot)
  | count :: rest => do
    if count < 0 then none else
      let (deps, suffix) ← parseRows count.toNat rest
      if Orca.Dag.validate deps then
        let records ← parseRecords suffix
        replay deps records
      else none
  | [] => none

def check (input : List Int) : List Int :=
  match checkInput input with
  | none => [-1]
  | some none => []
  | some (some snapshot) =>
    [Int.ofNat snapshot.runId, Int.ofNat snapshot.version, snapshot.updatedAt, Int.ofNat snapshot.state.code] ++
      snapshot.nodes.map fun node => Int.ofNat node.code

#guard check [0] == []
#guard check [1,0, 1,1,1,0,0, 1,2,2,1,0, 1,3,3,4,0, 1,4,4,4,0] == [1,4,4,1,3]
#guard check [1, 0, 8, 1, 20, 0, 0, 8, 2, 21, 1, 0] == [8, 2, 21, 0, 2]
#guard check [1, 0, 8, 1, 20, 0, 0, 8, 1, 21, 1, 0] == [-1]
#guard check [1, 0, 8, 1, 20, 0, 0, 8, 2, 21, 5, 0] == [-1]
#guard check [1, 0, 8, 1, 20, 0, 0, 8, 2, 21, 4, 0, 8, 3, 21, 5, 0] == [8, 3, 21, 4, 6]
#guard check [3, 0, 1, 0, 1, 1, 8, 1, 20, 0, 0, 8, 2, 21, 2, 0] == [8, 2, 21, 0, 5, 7, 7]

end Orca.Recovery
