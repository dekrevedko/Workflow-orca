import Std

namespace Orca.Durable

/-- One logical step visit between two waits. Internal recovery has its own fact. -/
inductive Fact where
  | start | register | matchWait | position | schedule | consume | fire
  | recover | step | complete | request | dropWait | completed | cancelled
  deriving DecidableEq, Repr

inductive Phase where
  | empty | started | firstWait | matched | moved | scheduled | retry | fired | recovered | resumed
  | committed | secondWait | matchedAgain | consumed | success | cancelling | dropped
  | done | stopped
  deriving DecidableEq, Repr

open Phase

def advance : Phase → Fact → Option Phase
  | empty, .start => some started
  | started, .register => some firstWait
  | firstWait, .matchWait => some matched
  | matched, .position => some moved
  | moved, .schedule => some scheduled
  | scheduled, .consume => some retry
  | retry, .fire => some fired
  | fired, .recover => some recovered
  | recovered, .position => some resumed
  | resumed, .step => some committed
  | committed, .register => some secondWait
  | secondWait, .matchWait => some matchedAgain
  | matchedAgain, .consume => some consumed
  | consumed, .complete => some success
  | success, .completed => some done
  | secondWait, .request => some cancelling
  | cancelling, .dropWait => some dropped
  | dropped, .cancelled => some stopped
  | _, _ => none

def replay (p : Phase) : List Fact → Option Phase
  | [] => some p
  | f :: rest => (advance p f).bind fun q => replay q rest

theorem replay_append (p : Phase) (xs ys : List Fact) :
    replay p (xs ++ ys) = (replay p xs).bind (fun q => replay q ys) := by
  induction xs generalizing p with
  | nil => rfl
  | cons f xs ih =>
    simp only [List.cons_append, replay]
    cases advance p f <;> simp [ih]

/-- Cursor is the number of facts, not the number of atomic batches. -/
def restore (cursor : Nat) (p : Phase) (tail : List Fact) : Option (Nat × Phase) :=
  (replay p tail).map (fun q => (cursor + tail.length, q))

theorem checkpoint_recovery (xs ys : List Fact) (p : Phase)
    (valid : replay empty xs = some p) :
    restore xs.length p ys = restore 0 empty (xs ++ ys) := by
  simp [restore, replay_append, valid]

theorem deterministic_replay (xs ys zs ws : List Fact) (p q : Phase)
    (left : replay empty xs = some p) (right : replay empty zs = some q)
    (same : xs ++ ys = zs ++ ws) :
    restore xs.length p ys = restore zs.length q ws := by
  rw [checkpoint_recovery xs ys p left, checkpoint_recovery zs ws q right, same]

def commits : Phase → Nat
  | committed | secondWait | matchedAgain | consumed | success | cancelling | dropped
  | done | stopped => 1
  | _ => 0

private theorem delta (p : Phase) (f : Fact) (q : Phase) (h : advance p f = some q) :
    commits q = commits p + (if f = .step then 1 else 0) := by
  cases p <;> cases f <;> simp [advance] at h <;> subst q <;> rfl

theorem count_commits (p q : Phase) (xs : List Fact) (h : replay p xs = some q) :
    commits q = commits p + xs.count Fact.step := by
  induction xs generalizing p with
  | nil => simp [replay] at h; simp [h]
  | cons f xs ih =>
    simp only [replay] at h
    cases a : advance p f with
    | none => simp [a] at h
    | some r =>
      simp [a] at h
      rw [ih r h, delta p f r a, List.count_cons]
      by_cases e : f = Fact.step <;> simp [e, Nat.add_assoc, Nat.add_comm]

theorem at_most_once (xs : List Fact) (q : Phase) (h : replay empty xs = some q) :
    xs.count Fact.step ≤ 1 := by
  have eq := count_commits empty q xs h
  cases q <;> simp [commits] at eq <;> omega

theorem terminal_exactly_once (xs : List Fact) (q : Phase) (h : replay empty xs = some q)
    (terminal : q = done ∨ q = stopped) : xs.count Fact.step = 1 := by
  have eq := count_commits empty q xs h
  rcases terminal with rfl | rfl <;> simpa [commits] using eq.symm

/-- An optimistic writer compares its captured stream version before appending. -/
def write (head expected : Nat) (p : Phase) (batch : List Fact) :=
  if head = expected then restore head p batch else none

theorem stale_after_commit (head : Nat) (p q : Phase) (batch more : List Fact) (n : Nat)
    (nonempty : batch ≠ []) (ok : write head head p batch = some (n, q)) :
    write n head q more = none := by
  simp [write, restore] at ok
  have pos := List.length_pos_iff.mpr nonempty
  obtain ⟨_, _, eq, _⟩ := ok
  exact ite_eq_right (by omega)

inductive History : List Fact → Phase → Prop where
  | initial : History [] empty
  | commit {xs batch p q expected n} : History xs p →
      write xs.length expected p batch = some (n, q) → History (xs ++ batch) q

theorem committed_replay {xs : List Fact} {p : Phase} (h : History xs p) :
    replay empty xs = some p := by
  induction h with
  | initial => rfl
  | @commit xs batch p q expected n _ ok ih =>
    rw [replay_append, ih]
    unfold write at ok
    split at ok
    · cases hr : replay p batch <;> simp [restore, hr] at ok
      simp [hr, ok]
    · contradiction

theorem committed_exactly_once {xs : List Fact} {p : Phase} (h : History xs p)
    (terminal : p = done ∨ p = stopped) : xs.count Fact.step = 1 :=
  terminal_exactly_once xs p (committed_replay h) terminal

def closed : Phase → Nat
  | done | stopped => 1
  | _ => 0

private theorem close_delta (p : Phase) (f : Fact) (q : Phase) (h : advance p f = some q) :
    closed q = closed p + (if f = .completed then 1 else 0) +
      (if f = .cancelled then 1 else 0) := by
  cases p <;> cases f <;> simp [advance] at h <;> subst q <;> rfl

theorem count_terminal (p q : Phase) (xs : List Fact) (h : replay p xs = some q) :
    closed q = closed p + xs.count Fact.completed + xs.count Fact.cancelled := by
  induction xs generalizing p with
  | nil => simp [replay] at h; simp [h]
  | cons f xs ih =>
    simp only [replay] at h
    cases a : advance p f with
    | none => simp [a] at h
    | some r =>
      simp [a] at h
      rw [ih r h, close_delta p f r a, List.count_cons, List.count_cons]
      simp only [beq_iff_eq]
      omega

theorem unique_terminal {xs : List Fact} {p : Phase} (h : History xs p)
    (terminal : p = done ∨ p = stopped) :
    xs.count Fact.completed + xs.count Fact.cancelled = 1 := by
  have eq := count_terminal empty p xs (committed_replay h)
  rcases terminal with rfl | rfl <;> simpa [closed] using eq.symm

theorem terminal_absorbing (p : Phase) (terminal : p = done ∨ p = stopped)
    (f : Fact) (rest : List Fact) : replay p (f :: rest) = none := by
  rcases terminal with rfl | rfl <;> cases f <;> rfl

private def decode (i : Int) : Option Fact :=
  if i < 0 then none else
    ([.start, .register, .matchWait, .position, .schedule, .consume, .fire, .recover,
      .step, .complete, .request, .dropWait, .completed, .cancelled] : List Fact)[i.toNat]?

private def flag (b : Bool) : Int := if b then 1 else 0

-- Version, status, active waits, pending resumes, timers, business commits, named outcome.
private def snapshot (n : Nat) (p : Phase) : List Int :=
  let status : Int := match p with
    | empty => 0
    | firstWait | secondWait | scheduled | retry => 2
    | cancelling | dropped => 3
    | success | done => 4
    | stopped => 5
    | _ => 1
  [n, status, flag ([firstWait, secondWait, cancelling].contains p),
    flag ([matched, moved, scheduled, matchedAgain].contains p),
    flag ([scheduled, retry].contains p), commits p, flag ([success, done].contains p)]

def check (input : List Int) : List Int := Id.run do
  let cut :: expected :: codes := input | return [-1]
  if cut < 0 || expected < 0 || cut.toNat > codes.length then return [-1]
  let some facts := codes.mapM decode | return [-1]
  let some p := replay empty (facts.take cut.toNat) | return [-1]
  let some (n, q) := write cut.toNat expected.toNat p (facts.drop cut.toNat) | return [-1]
  return snapshot n q

#guard check [2,2,0,1,2] == [3,1,0,1,0,0,0]
#guard check [2,1,0,1,2] == [-1]
#guard check [0,0,0,1,2,3,4,5,6,7,3,8] == [10,1,0,0,0,1,0]
#guard check [0,0,0,1,2,3,4,5,6,7,8] == [-1]
#guard check [0,0,0,1,2,3,4,5,6,7,3,8,8] == [-1]

end Orca.Durable
