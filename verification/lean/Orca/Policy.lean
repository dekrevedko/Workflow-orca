import Std

namespace Orca.Policy

inductive Decision where
  | cancel
  | accept
  | retry
  | fail
  deriving DecidableEq

def decide (cancelled failed : Bool) (ticks : Int) (attempt limit : Nat) : Decision :=
  if cancelled then .cancel else if !failed && ticks < 0 then .accept
  else if attempt < limit then .retry else .fail

theorem cancellation_wins (failed : Bool) (ticks : Int) (i limit : Nat) :
    decide true failed ticks i limit = .cancel := rfl

theorem strict_deadline (failed : Bool) (ticks : Int) (i limit : Nat) (due : 0 ≤ ticks) :
    decide false failed ticks i limit ≠ .accept := by
  simp [decide, Int.not_lt.mpr due]
  split <;> decide

theorem bounded_retry (c f : Bool) (t : Int) (i limit : Nat)
    (retry : decide c f t i limit = .retry) : i + 1 ≤ limit ∧ c = false := by
  unfold decide at retry
  split at retry
  · contradiction
  next h =>
    split at retry
    · contradiction
    split at retry
    · exact ⟨by omega, by simpa using h⟩
    · contradiction

/-- Join only when all distinct child slots hold successful outcomes. -/
def join (slots : List (Option Nat)) := (slots.mapM id).map List.sum

theorem incomplete_blocked (xs ys : List (Option Nat)) : join (xs ++ none :: ys) = none := by
  induction xs with
  | nil => rfl
  | cons a xs ih =>
    unfold join at *
    cases a <;> simp [List.mapM_cons] at *

theorem joined_sum (values : List Nat) : join (values.map some) = some values.sum := by
  have h : (values.map some).mapM id = some values := by
    induction values <;> simp_all [List.mapM_cons]
  simp [join, h]

-- One challenged lane. Its replacement attempt succeeds immediately.
def check : List Int → List Int
  | [width, ticks, failure, limit, cancel] =>
    let d := decide (cancel == 1) (failure == 1) ticks 1 limit.toNat
    let values := (List.range' 1 width.toNat)
    let result := (join (values.map some)).getD 0
    match d with
    | .cancel => [2,1,0]
    | .fail => [1,1,0]
    | .retry => [0,2,result]
    | .accept => [0,1,result]
  | _ => [-1]

#guard check [2,0,0,2,0] == [0,2,3]
#guard check [2,0,1,2,1] == [2,1,0]
end Orca.Policy
