import Orca.Recovery

namespace Orca.Cancellation

open Scheduler Recovery

/-- Receipt lookup has already selected the operation identity on this run. -/
structure Receipt where
  fingerprint : Nat
  version : Nat

inductive Decision where
  | existing (version : Nat)
  | conflict
  | invalidTurn
  | invalidState
  | proceed
  deriving DecidableEq, Repr

/-- The fresh turn check includes the expected version, purpose and live unused ticket.
    Passing this gate still requires a valid record, checkpoint and terminal closure. -/
def gate (phase : RunState) (prior : Option Receipt) (intent : Nat) (turn : Bool) : Decision :=
  match prior with
  | some r => if r.fingerprint = intent then .existing r.version else .conflict
  | none => if !turn then .invalidTurn else if phase = .running then .proceed else .invalidState

theorem receipt_precedence (phase : RunState) (r : Receipt) (turn : Bool) :
    gate phase (some r) r.fingerprint turn = .existing r.version := by simp [gate]

theorem changed_intent_conflicts (phase : RunState) (r : Receipt) (turn : Bool)
    (intent : Nat) (different : r.fingerprint ≠ intent) :
    gate phase (some r) intent turn = .conflict := by simp [gate, different]

theorem fresh_gate_iff (phase : RunState) (prior : Option Receipt) (intent : Nat) (turn : Bool) :
    gate phase prior intent turn = .proceed ↔
      prior = none ∧ turn = true ∧ phase = .running := by
  cases prior <;> cases turn <;> simp [gate] <;> split <;> simp_all

/-- Old empty barriers can be replayed even though a fresh request cannot write one. -/
theorem read_write_boundary (s : Snapshot) (phase : s.state = .cancellationRequested)
    (empty : s.nodes.any beforeCancellation = false) (intent : Nat) :
    apply s.deps (some s) ⟨s.runId, s.version + 1, s.updatedAt, .cancellationRequested⟩ ≠ none ∧
    gate s.state none intent true = .invalidState :=
  ⟨(repeated_barrier_iff s phase).mpr empty, by simp [gate, phase]⟩

#guard gate .integrityFault none 3 true == .invalidState
#guard gate .cancellationRequested (some ⟨3, 7⟩) 3 false == .existing 7

end Orca.Cancellation
