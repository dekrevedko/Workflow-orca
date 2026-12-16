import Std

namespace Orca.Takeover

structure Lease where
  attempt : Nat
  deadline : Nat
  done : Bool
  deriving DecidableEq

def claim (s : Lease) (now ttl : Nat) : Lease :=
  if s.done || now < s.deadline then s else ⟨s.attempt + 1, now + ttl, false⟩

def settle (s : Lease) (ticket : Nat) : Lease :=
  if ticket > 0 ∧ ticket = s.attempt then { s with done := true } else s

theorem before_expiry (s : Lease) (now ttl : Nat) (early : now < s.deadline) :
    claim s now ttl = s := by simp [claim, early]

theorem replacement_advances (s : Lease) (now ttl : Nat)
    (live : s.done = false) (due : now ≥ s.deadline) :
    (claim s now ttl).attempt = s.attempt + 1 := by simp [claim, live, Nat.not_lt.mpr due]

theorem all_old_attempts_fenced (s : Lease) (now ttl ticket : Nat)
    (live : s.done = false) (due : now ≥ s.deadline) (old : ticket ≤ s.attempt) :
    settle (claim s now ttl) ticket = claim s now ttl := by
  have next := replacement_advances s now ttl live due
  have neq : ticket ≠ (claim s now ttl).attempt := by omega
  simp [settle, neq]

theorem terminal_absorbing (s : Lease) (now ttl : Nat) (done : s.done = true) :
    claim s now ttl = s := by simp [claim, done]

end Orca.Takeover
