import Std

namespace Orca.Fence

/-- One run. The caller supplies fresh request identities at the head of the queue. -/
structure Ticket where
  owner : Nat
  request : Nat
  token : Nat
  deriving DecidableEq, Repr

structure State where
  current : Ticket := ⟨0, 0, 0⟩
  active : Bool := false
  clock : Nat := 0
  expiry : Nat := 0
  deadline : Nat := 0
  used : Bool := false
  version : Nat := 1
  deriving Repr

inductive Action where
  | acquire (owner request : Nat)
  | renew (ticket : Ticket)
  | release (ticket : Ticket)
  | append (ticket : Ticket)
  | replay
  deriving Repr

def live (s : State) (t : Ticket) : Bool :=
  s.active && decide (s.current = t ∧ s.clock < s.expiry ∧ s.clock < s.deadline)

/-- Seconds, five-second leases, fifteen-second maximum turn. The replay action
    denotes a verified, identical operation receipt. New writes assume the correct
    run, purpose, expected version and a well-formed mutation. -/
def step (s : State) (sample : Nat) (a : Action) : State :=
  let now := max s.clock sample
  let u := {s with clock := now}
  match a with
  | .acquire owner request =>
    if live u u.current then u
    else {u with current := ⟨owner, request, s.current.token + 1⟩, active := true,
                 expiry := now + 5, deadline := now + 15, used := false}
  | .renew t => if live u t then {u with expiry := min (now + 5) u.deadline} else u
  | .release t => if u.current = t then {u with active := false} else u
  | .append t => if live u t && !u.used then {u with used := true, version := u.version + 1} else u
  | .replay => s

theorem write_requires_live {s : State} {n : Nat} {t : Ticket}
    (w : (step s n (.append t)).version ≠ s.version) :
    s.current = t ∧ s.active = true ∧ max s.clock n < s.expiry ∧
    max s.clock n < s.deadline ∧ s.used = false := by
  simp [step, live] at w
  split at w <;> simp_all

theorem exclusive {s : State} {n m : Nat} {a b : Ticket}
    (ha : (step s n (.append a)).version ≠ s.version)
    (hb : (step s m (.append b)).version ≠ s.version) : a = b :=
  (write_requires_live ha).1.symm.trans (write_requires_live hb).1

def run (s : State) (xs : List (Nat × Action)) : State :=
  xs.foldl (fun u e => step u e.1 e.2) s

/-- Token monotonicity and the spent-turn bit survive every interleaving. -/
private theorem progress (s : State) (n : Nat) (a : Action) :
    s.current.token < (step s n a).current.token ∨
    ((step s n a).current.token = s.current.token ∧
      (s.used = true → (step s n a).used = true)) := by
  cases a <;> simp [step] <;> split <;> simp

theorem no_second_write (s : State) (xs : List (Nat × Action)) (t : Ticket)
    (spent : t.token < s.current.token ∨ (t.token = s.current.token ∧ s.used = true))
    (n : Nat) : (step (run s xs) n (.append t)).version = (run s xs).version := by
  induction xs generalizing s with
  | nil =>
    apply Classical.byContradiction
    intro w
    have h := write_requires_live w
    simp [run] at h
    rcases h with ⟨rfl, _, _, _, unused⟩
    simp [unused] at spent
  | cons e xs ih =>
    apply ih (step s e.1 e.2)
    rcases progress s e.1 e.2 with lt | ⟨eq, keep⟩
    · left
      omega
    · rw [eq]
      exact spent.imp_right fun h => ⟨h.1, keep h.2⟩

theorem committed_once {s : State} {n : Nat} {t : Ticket}
    (w : (step s n (.append t)).version ≠ s.version)
    (xs : List (Nat × Action)) (m : Nat) :
    let later := run (step s n (.append t)) xs
    (step later m (.append t)).version = later.version := by
  apply no_second_write
  have h := write_requires_live w
  right
  simp [step, live, h.1, h.2.1, h.2.2.1, h.2.2.2.1, h.2.2.2.2]

theorem old_release (s : State) (n : Nat) (t : Ticket) (old : t.token < s.current.token) :
    step s n (.release t) = {s with clock := max s.clock n} := by
  have ne : s.current ≠ t := by intro h; subst t; omega
  simp [step, ne]

theorem renewal_bound (s : State) (n : Nat) (t : Ticket) (h : s.expiry ≤ s.deadline) :
    (step s n (.renew t)).expiry ≤ s.deadline := by
  simp [step]
  split
  · exact Nat.min_le_right _ _
  · exact h

theorem live_owner_retained (s : State) (n owner request : Nat)
    (active : s.active = true) (unexpired : max s.clock n < s.expiry)
    (beforeDeadline : max s.clock n < s.deadline) :
    step s n (.acquire owner request) = {s with clock := max s.clock n} := by
  simp [step, live, active, unexpired, beforeDeadline]

theorem replaced_never_writes (s : State) (n owner request : Nat)
    (replaced : (step s n (.acquire owner request)).current ≠ s.current)
    (xs : List (Nat × Action)) (m : Nat) :
    let later := run (step s n (.acquire owner request)) xs
    (step later m (.append s.current)).version = later.version := by
  apply no_second_write
  left
  simp [step] at replaced ⊢
  split <;> simp_all

theorem clock_monotone (s : State) (n : Nat) (a : Action) :
    s.clock ≤ (step s n a).clock := by
  cases a <;> simp [step] <;> split <;> simp <;> omega

theorem replay_read_only (s : State) (n : Nat) : step s n .replay = s := rfl

-- Two-owner traces. Ticket i denotes the ith grant. A forged owner uses code 3.
private def decode (kind who : Nat) : Action :=
  let t : Ticket := if who = 3 then ⟨2, 1, 1⟩ else ⟨who, who, who⟩
  match kind with
  | 0 => .acquire who who
  | 1 => .renew t
  | 2 => .release t
  | 3 => .append t
  | _ => .replay

private def trace (s : State) : List Int → List Int
  | k :: who :: n :: rest =>
    let u := step s n.toNat (decode k.toNat who.toNat)
    [Int.ofNat u.current.token, if u.active then Int.ofNat u.current.owner else 0,
      Int.ofNat u.version, Int.ofNat u.clock, if u.active then Int.ofNat u.expiry else 0] ++ trace u rest
  | _ => []

def check := trace {}

#guard (check [0,1,0, 0,2,5, 3,1,5]).drop 10 == [2,2,1,5,10]
end Orca.Fence
