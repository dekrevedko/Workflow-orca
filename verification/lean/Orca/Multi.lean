import Std

namespace Orca.Multi

/-- A started linear run. Visit identities are one-based ordinals in this run. -/
structure State where
  visits : List Nat := []
  issued : Bool := false
  closed : Bool := false
  deriving DecidableEq, Repr

def version (s : State) : Nat :=
  1 + 2 * s.visits.length + s.issued.toNat + 2 * s.closed.toNat

inductive Batch where
  | issue
  | finish (visit : Nat)
  | close
  deriving DecidableEq, Repr

/-- Only the atomic provider decision changes durable state. A missing reply
after that decision leaves the same state as a delivered reply. -/
def appendBatch (width expected : Nat) (s : State) (b : Batch) : Option State :=
  if expected ≠ version s ∨ s.closed then none else
  match b with
  | .issue =>
    if !s.issued && s.visits.length < width then some { s with issued := true } else none
  | .finish i =>
    if s.issued && i = s.visits.length + 1 && i ≤ width then
      some { s with visits := s.visits ++ [i], issued := false }
    else none
  | .close =>
    if !s.issued && s.visits.length = width then some { s with closed := true } else none

inductive Action where
  | crashBefore
  | write (expected : Nat) (batch : Batch) (lostReply : Bool)

def applyAction (width : Nat) (s : State) : Action → State
  | .crashBefore => s
  | .write expected b _ => (appendBatch width expected s b).getD s

def execute (width : Nat) (s : State) (xs : List Action) := xs.foldl (applyAction width) s

theorem restart_suffix (width : Nat) (s : State) (xs ys : List Action) :
    execute width s (xs ++ ys) = execute width (execute width s xs) ys := by
  simp [execute]

theorem crash_before (width : Nat) (s : State) :
    applyAction width s .crashBefore = s := rfl

theorem lost_reply (w v : Nat) (s : State) (b : Batch) :
    applyAction w s (.write v b true) = applyAction w s (.write v b false) := rfl

theorem accepted_advances (w v : Nat) (s t : State) (b : Batch)
    (ok : appendBatch w v s b = some t) : version s = v ∧ v < version t := by
  unfold appendBatch at ok
  split at ok
  · contradiction
  next valid =>
    simp at valid
    cases b <;> simp [valid] at ok <;> obtain ⟨cond, rfl⟩ := ok <;>
      simp_all [version] <;> omega

theorem competing_writer_fenced (w v : Nat) (s t : State) (a b : Batch)
    (ok : appendBatch w v s a = some t) : appendBatch w v t b = none := by
  have diff := Nat.ne_of_lt (accepted_advances w v s t a ok).2
  simp [appendBatch, diff]

theorem terminal_stable (w : Nat) (s : State) (h : s.closed = true) (xs : List Action) :
    execute w s xs = s := by
  induction xs with
  | nil => rfl
  | cons a xs ih =>
    have eq : applyAction w s a = s := by cases a <;> simp [applyAction, appendBatch, h]
    simpa [execute, eq] using ih

def Valid (w : Nat) (s : State) : Prop :=
  s.visits = List.range' 1 s.visits.length ∧ s.visits.length ≤ w ∧
  (s.closed = true → s.visits.length = w)

private theorem preserve (w : Nat) (s : State) (a : Action) (h : Valid w s) :
    Valid w (applyAction w s a) := by
  cases a with
  | crashBefore => exact h
  | write v b lost =>
    simp only [applyAction, appendBatch]
    split
    · exact h
    next valid =>
      simp at valid
      obtain ⟨seq, bound, _⟩ := h
      cases b with
      | issue => simp only; split <;> exact ⟨seq, bound, by simp [valid]⟩
      | close => simp only; split
                 · rename_i hc; simp at hc; exact ⟨seq, bound, fun _ => hc.2⟩
                 · exact ⟨seq, bound, by simp [valid]⟩
      | finish i =>
        simp only
        split
        next cond =>
          simp at cond
          simp only [Option.getD_some, Valid, List.length_append, List.length_singleton]
          refine ⟨?_, by omega, by simp [valid]⟩
          rw [List.range'_1_concat]
          rw [← seq, cond.1.2, Nat.add_comm 1]
        next => exact ⟨seq, bound, by simp [valid]⟩

theorem valid_history (w : Nat) (xs : List Action) : Valid w (execute w {} xs) := by
  suffices ∀ s, Valid w s → Valid w (execute w s xs) from this {} (by simp [Valid])
  induction xs with
  | nil => exact fun _ h => h
  | cons a xs ih => exact fun s h => ih _ (preserve w s a h)

theorem no_duplicate_visits (w : Nat) (xs : List Action) :
    (execute w {} xs).visits.Nodup := by
  rw [(valid_history w xs).1]
  exact List.nodup_range'

theorem complete_in_order (w : Nat) (xs : List Action) (done : (execute w {} xs).closed = true) :
    (execute w {} xs).visits = List.range' 1 w := by
  obtain ⟨seq, _, full⟩ := valid_history w xs
  exact seq.trans (by rw [full done])

/-- Expected version, batch code (0 issue, positive visit, -1 close), observation
    (0 conflict, 1 committed, 2 stopped before send, 3 committed without reply,
     4 staged and rolled back on database crash). -/
private def observe (width : Nat) (s : State) : List Int → Option State
  | [] => some s
  | v :: code :: result :: rest => do
    if v < 0 || code < -1 then none else
    let batch := if code == -1 then Batch.close else if code == 0 then Batch.issue else Batch.finish code.toNat
    let accepted := appendBatch width v.toNat s batch
    let action ← match result with
      | 0 => if v.toNat < version s && accepted.isNone then some (.write v.toNat batch false) else none
      | 1 | 3 => if accepted.isSome then some (.write v.toNat batch (result == 3)) else none
      | 2 | 4 => if accepted.isSome then some .crashBefore else none
      | _ => none
    observe width (applyAction width s action) rest
  | _ => none

def check (input : List Int) : List Int := Id.run do
  let width :: trace := input | return [-1]
  if width < 1 then return [-1]
  let some s := observe width.toNat {} trace | return [-1]
  let value := s.visits.foldl (fun a i => a * 10 + i) 0
  return ([version s, value, s.closed.toNat, s.issued.toNat] ++ s.visits).map Int.ofNat

#guard check [1, 1,0,1, 2,1,2, 2,1,3, 2,1,0, 3,-1,1] == [5,1,1,0,1]
#guard check [2, 1,0,1, 2,2,1] == [-1]
#guard check [1, 1,0,1, 2,1,3, 2,1,1] == [-1]

end Orca.Multi
