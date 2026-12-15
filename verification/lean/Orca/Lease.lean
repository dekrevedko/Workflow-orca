import Std

namespace Orca.Lease

/-- Each ticket atom identifies the full immutable ticket, including generation
and deadlines. Units are accounted separately per pool. -/
structure Grant where
  owner : Nat
  holder : Nat
  token : Nat
  tickets : List Nat
  deriving DecidableEq

structure Pool where
  free : Nat
  owned : Nat
  promoted : Nat
  winner : Option Nat
  deriving DecidableEq

def capacity (p : Pool) := p.free + p.owned + p.promoted

def release (p : Pool) (id demand : Nat) : Pool :=
  if p.winner.isSome then p else
  let units := min demand (p.free + p.owned)
  ⟨p.free + p.owned - units, 0, p.promoted + units, some id⟩

theorem conserved (p : Pool) (id demand : Nat) :
    capacity (release p id demand) = capacity p := by
  unfold release
  split
  · rfl
  · simp only [capacity]; omega

theorem first_winner (p : Pool) (id demand : Nat) (openSlot : p.winner = none) :
    (release p id demand).winner = some id := by simp [release, openSlot]

theorem no_second_release (p : Pool) (a b x y : Nat) :
    release (release p a x) b y = release p a x := by
  cases h : p.winner <;> simp [release, h]

/-- A committed quarantine freezes a complete original ticket group.
The publication compares the group as a multiset. -/
def authorized (expected actual : Grant) : Prop :=
  expected.owner = actual.owner ∧ expected.holder = actual.holder ∧
  expected.token = actual.token ∧ expected.tickets ≠ [] ∧
  expected.tickets.Nodup ∧ expected.tickets.Perm actual.tickets

noncomputable def reconcile (expected actual : Grant) (receipt published : Option Nat) : Option Nat :=
  open Classical in
  if authorized expected actual then published.or receipt else published

theorem quarantine_guard (g r : Grant) (receipt : Option Nat) (id : Nat)
    (closed : reconcile g r receipt none = some id) :
    authorized g r ∧ receipt = some id := by
  unfold reconcile at closed
  split at closed
  · exact ⟨by assumption, closed⟩
  · contradiction

theorem complete_grant (g r : Grant) (h : authorized g r) :
    r.tickets.Nodup ∧ g.tickets.length = r.tickets.length ∧
    (∀ t, t ∈ g.tickets ↔ t ∈ r.tickets) := by
  obtain ⟨_, _, _, _, unique, perm⟩ := h
  exact ⟨perm.nodup_iff.mp unique, perm.length_eq, fun _ => perm.mem_iff⟩

theorem reconcile_idempotent (g r : Grant) (receipt published : Option Nat) :
    reconcile g r receipt (reconcile g r receipt published) = reconcile g r receipt published := by
  unfold reconcile
  split <;> cases published <;> cases receipt <;> rfl

end Orca.Lease
