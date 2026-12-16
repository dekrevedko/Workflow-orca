import Std

namespace Orca.Delivery

/-- One received input, one stream, one stable outgoing identity. -/
structure State where
  version : Nat := 1
  checkpoint : Nat := 1
  applied : Bool := false
  effects : Nat := 0
  deriving DecidableEq

inductive Cut where
  | rollback
  | lost
  | acknowledged
  deriving DecidableEq

def append (s : State) (expected : Nat) (cut : Cut) : State :=
  if cut = .rollback ∨ s.version ≠ expected ∨ s.applied then s else
  ⟨s.version + 1, s.version + 1, true, s.effects + 1⟩

def run (xs : List (Nat × Cut)) := xs.foldl (fun s a => append s a.1 a.2) {}

def committed : State := ⟨2, 2, true, 1⟩

theorem atomic_prefix (xs : List (Nat × Cut)) :
    run xs = {} ∨ run xs = committed := by
  suffices ∀ s : State, (s = {} ∨ s = committed) →
      (xs.foldl (fun s a => append s a.1 a.2) s = {} ∨
       xs.foldl (fun s a => append s a.1 a.2) s = committed) from this {} (.inl rfl)
  induction xs with
  | nil => exact fun _ h => h
  | cons a xs ih =>
    intro s h
    apply ih
    change append s a.1 a.2 = {} ∨ append s a.1 a.2 = committed
    rcases h with rfl | rfl <;> unfold append <;> split <;> first | exact .inl rfl | exact .inr rfl | simp [committed] at *

theorem no_orphan (xs : List (Nat × Cut)) :
    (run xs).effects = (run xs).applied.toNat ∧ (run xs).effects ≤ 1 ∧
    (run xs).checkpoint = (run xs).version := by
  rcases atomic_prefix xs with h | h <;> rw [h] <;> decide

theorem retry_ambiguous (xs : List (Nat × Cut)) :
    append (run xs) 1 .acknowledged = committed := by
  rcases atomic_prefix xs with h | h <;> rw [h] <;> decide

theorem lost_ack (s : State) (v : Nat) : append s v .lost = append s v .acknowledged := by
  simp [append]

def check (xs : List Int) : List Int := Id.run do
  let mut trace : List (Nat × Cut) := []
  for x in xs do
    match x with
    | 0 => trace := (1,.rollback) :: trace
    | 1 => trace := (1,.lost) :: trace
    | 2 => trace := (1,.acknowledged) :: trace
    | 3 => trace := (0,.acknowledged) :: trace
    | _ => return [-1]
  let s := run trace.reverse
  return [s.version, s.checkpoint, s.applied.toNat, s.effects]

#guard check [0,3] == [1,1,0,0]
#guard check [1,2,2] == [2,2,1,1]
end Orca.Delivery
