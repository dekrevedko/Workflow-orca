import Orca.Delivery

namespace Orca.Projection
open Delivery

/-- Separate durable rows and a private, potentially abandoned prepared write. -/
structure Rows where
  journal : List Nat
  cursor : Nat
  inbox : Bool
  outbox : List Nat
  prepared : Option Nat

def visible (r : Rows) : State :=
  ⟨r.journal.length, r.cursor, r.inbox, r.outbox.length⟩

def transact (r : Rows) (v : Nat) (cut : Cut) : Rows :=
  if r.inbox || r.journal.length != v then r else
  match cut with
  | .rollback => { r with prepared := some v }
  | _ => ⟨v :: r.journal, v + 1, true, v :: r.outbox, none⟩

theorem step (r : Rows) (v : Nat) (cut : Cut) :
    visible (transact r v cut) = append (visible r) v cut := by
  cases cut <;> cases h : r.inbox <;> by_cases e : r.journal.length = v <;>
    simp [transact, visible, append, h, e]

def observe {α : Type} (read : α → State) (write : α → Nat → Cut → α)
    (s : α) : List (Nat × Cut) → List State
  | [] => [read s]
  | (v,c) :: xs => read s :: observe read write (write s v c) xs

theorem same_trace (xs : List (Nat × Cut)) (r : Rows) :
    observe visible transact r xs = observe id append (visible r) xs := by
  induction xs generalizing r with
  | nil => rfl
  | cons a xs ih =>
    obtain ⟨v,c⟩ := a
    simp only [observe, ih, step, id_eq]

end Orca.Projection
