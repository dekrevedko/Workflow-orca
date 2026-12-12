import Std

namespace Orca.Join

/-- Inputs to the coordinator after authoritative child-history and binding checks. -/
inductive Terminal where
  | completed | failed | timedOut | terminated | cancelled
  deriving DecidableEq, Repr

inductive Origin where
  | independent | owningDag | legacyUnknown
  deriving DecidableEq, Repr

inductive NodeState where
  | succeeded | failed | cancelled
  deriving DecidableEq, Repr

inductive FailureCode where
  | childFailed | childTimedOut | childTerminated | childCancelled
  deriving DecidableEq, Repr

structure Output where
  contract : String
  fingerprint : String
  bytes : List Nat
  deriving DecidableEq, Repr

structure Fact where
  terminal : Terminal
  origin : Option Origin
  output : Option Output
  deriving DecidableEq, Repr

structure Joined where
  state : NodeState
  code : Option FailureCode
  output : Option Output
  deriving DecidableEq, Repr

def classify (fact : Fact) : Joined :=
  let (state, code) :=
    match fact.terminal, fact.origin with
    | .completed, _ => (.succeeded, none)
    | .failed, _ => (.failed, some .childFailed)
    | .timedOut, _ => (.failed, some .childTimedOut)
    | .terminated, _ => (.failed, some .childTerminated)
    | .cancelled, some .owningDag => (.cancelled, none)
    | .cancelled, _ => (.failed, some .childCancelled)
  ⟨state, code, fact.output⟩

/-- A first join needs sufficient cancellation evidence at the current fence. -/
def firstJoin (barrier : Bool) (fact : Fact) : Option Joined :=
  match fact.origin, barrier with
  | some .legacyUnknown, true | some .owningDag, false => none
  | _, _ => some (classify fact)

def replayExpected (saved : Joined) (fact : Fact) : Joined :=
  if fact.origin = some .legacyUnknown ∧ saved.state = .cancelled then
    ⟨.cancelled, none, fact.output⟩
  else classify fact

def replayMatches (saved : Joined) (fact : Fact) : Bool :=
  decide (saved = replayExpected saved fact)

inductive Decision where
  | rejected | committed | existing
  deriving DecidableEq, Repr

/-- One admitted occurrence. The journal projects only its committed child joins. -/
structure Run where
  barrier : Bool
  history : List Joined
  deriving DecidableEq, Repr

def requestCancellation (run : Run) : Run := { run with barrier := true }

def handle (run : Run) (fact : Fact) : Decision × Run :=
  match run.history with
  | saved :: _ => (if replayMatches saved fact then .existing else .rejected, run)
  | [] =>
    match firstJoin run.barrier fact with
    | none => (.rejected, run)
    | some joined => (.committed, { run with history := [joined] })

theorem independent_first_join (barrier : Bool) (output : Option Output) :
    firstJoin barrier ⟨.cancelled, some .independent, output⟩ =
      some ⟨.failed, some .childCancelled, output⟩ := by
  cases barrier <;> rfl

theorem owning_first_join_requires_barrier (barrier : Bool) (output : Option Output) :
    firstJoin barrier ⟨.cancelled, some .owningDag, output⟩ =
      if barrier then some ⟨.cancelled, none, output⟩ else none := by
  cases barrier <;> rfl

theorem legacy_first_join_requires_running (barrier : Bool) (output : Option Output) :
    firstJoin barrier ⟨.cancelled, some .legacyUnknown, output⟩ =
      if barrier then none else some ⟨.failed, some .childCancelled, output⟩ := by
  cases barrier <;> rfl

theorem replay_matches_known_iff (saved : Joined) (fact : Fact)
    (known : fact.origin ≠ some .legacyUnknown) :
    replayMatches saved fact = true ↔ saved = classify fact := by
  simp [replayMatches, replayExpected, known]

theorem legacy_cancelled_replay_matches_iff (saved : Joined) (output : Option Output) :
    replayMatches saved ⟨.cancelled, some .legacyUnknown, output⟩ = true ↔
      saved = ⟨.cancelled, none, output⟩ ∨
      saved = ⟨.failed, some .childCancelled, output⟩ := by
  by_cases isCancelled : saved.state = .cancelled
  · simp [replayMatches, replayExpected, isCancelled]
    intro impossible
    cases impossible
    contradiction
  · simp [replayMatches, replayExpected, isCancelled, classify]
    intro impossible
    cases impossible
    contradiction

theorem changed_output_rejected (saved : Joined) (fact : Fact)
    (different : saved.output ≠ fact.output) : replayMatches saved fact = false := by
  have output_eq : (replayExpected saved fact).output = fact.output := by
    unfold replayExpected
    split
    · rfl
    · cases fact.terminal <;> cases fact.origin <;> rfl
  have notEqual : saved ≠ replayExpected saved fact := by
    intro equal
    exact different ((congrArg Joined.output equal).trans output_eq)
  simp [replayMatches, notEqual]

theorem replay_preserves_committed_run (barrier : Bool) (saved : Joined)
    (rest : List Joined) (fact : Fact) :
    (handle ⟨barrier, saved :: rest⟩ fact).2 = ⟨barrier, saved :: rest⟩ := rfl

theorem replay_decision_independent_of_barrier (barrier₁ barrier₂ : Bool)
    (saved : Joined) (rest : List Joined) (fact : Fact) :
    (handle ⟨barrier₁, saved :: rest⟩ fact).1 =
      (handle ⟨barrier₂, saved :: rest⟩ fact).1 := rfl

theorem duplicate_after_cancellation (barrier : Bool) (fact : Fact) (saved : Joined)
    (committed : firstJoin barrier fact = some saved) :
    let run := (handle ⟨barrier, []⟩ fact).2
    let cancelled := requestCancellation run
    handle cancelled fact = (.existing, cancelled) := by
  have classified : saved = classify fact := by
    cases h : fact.origin <;> cases barrier <;>
      simp [firstJoin, h] at committed
    case none.false | none.true => exact committed.symm
    case some.false origin =>
      cases origin <;> simp_all
    case some.true origin =>
      cases origin <;> simp_all
  have matched : replayMatches saved fact = true := by
    unfold replayMatches replayExpected
    split
    · rename_i legacy
      obtain ⟨origin, cancelled⟩ := legacy
      have impossible : (classify fact).state ≠ .cancelled := by
        cases status : fact.terminal <;> simp [classify, status, origin]
      exact False.elim (impossible (classified ▸ cancelled))
    · simp [classified]
  simp [handle, committed, requestCancellation, matched]

theorem at_most_one_join (run : Run) (fact : Fact) (valid : run.history.length ≤ 1) :
    (handle run fact).2.history.length ≤ 1 := by
  cases history : run.history with
  | nil => cases first : firstJoin run.barrier fact <;> simp [handle, history, first]
  | cons saved rest => simpa [handle, history] using valid

private def parseBarrier : Int → Option Bool
  | 0 => some false
  | 1 => some true
  | _ => none

private def parseOutput : Int → Option (Option Output)
  | 0 => some none
  | 1 => some (some ⟨"out", "output42", [52, 50]⟩)
  | 2 => some (some ⟨"out", "output43", [52, 51]⟩)
  | 3 => some (some ⟨"alternate-out", "output42", [52, 50]⟩)
  | _ => none

private def parseFact (terminal origin output : Int) : Option Fact := do
  let value ← parseOutput output
  match terminal, origin, value with
  | 0, 0, value => some ⟨.completed, none, value⟩
  | 1, 0, none => some ⟨.failed, none, none⟩
  | 2, 0, none => some ⟨.timedOut, none, none⟩
  | 3, 0, none => some ⟨.terminated, none, none⟩
  | 4, 1, none => some ⟨.cancelled, some .independent, none⟩
  | 4, 2, none => some ⟨.cancelled, some .owningDag, none⟩
  | 4, 3, none => some ⟨.cancelled, some .legacyUnknown, none⟩
  | _, _, _ => none

private def encodeOutput (output : Option Output) : Int :=
  if output = none then 0
  else if output = (parseOutput 1).join then 1
  else if output = (parseOutput 2).join then 2
  else if output = (parseOutput 3).join then 3
  else -1

private def encodeJoined (joined : Joined) : List Int :=
  let state := match joined.state with
    | .succeeded => 1
    | .failed => 2
    | .cancelled => 3
  let code := match joined.code with
    | none => 0
    | some .childFailed => 1
    | some .childTimedOut => 2
    | some .childTerminated => 3
    | some .childCancelled => 4
  [state, code, encodeOutput joined.output]

private def encode (result : Decision × Run) : List Int :=
  let decision := match result.1 with
    | .rejected => 0
    | .committed => 1
    | .existing => 2
  decision :: Int.ofNat result.2.history.length ::
    (result.2.history.head?.map encodeJoined).getD [0, 0, 0]

/-- Each encoded outcome reports the disposition, join count, and saved state, code and output. -/
def check (input : List Int) : List Int :=
  let result : Option (List Int) := do
    match input with
    | [0, barrier, terminal, origin, output] =>
      let fact ← parseFact terminal origin output
      return encode (handle ⟨← parseBarrier barrier, []⟩ fact)
    | [1, before, terminal, origin, output, after, observedStatus, observedOrigin, observedOutput] =>
      let barrier ← parseBarrier before
      let laterBarrier ← parseBarrier after
      let first := handle ⟨barrier, []⟩ (← parseFact terminal origin output)
      if first.1 ≠ .committed ∨ (barrier && !laterBarrier) then none
      else
        let run := if laterBarrier then requestCancellation first.2 else first.2
        let fact ← parseFact observedStatus observedOrigin observedOutput
        return encode first ++ encode (handle run fact)
    | _ => none
  result.getD []

-- The service reads the same independently cancelled child after cancellation starts.
#guard check [1, 0, 4, 1, 0, 1, 4, 1, 0] == [1, 1, 2, 4, 0, 2, 1, 2, 4, 0]
#guard check [0, 1, 4, 1, 0] == [1, 1, 2, 4, 0]
#guard check [0, 0, 4, 2, 0] == [0, 0, 0, 0, 0]
#guard check [0, 1, 4, 2, 0] == [1, 1, 3, 0, 0]
#guard check [0, 1, 4, 3, 0] == [0, 0, 0, 0, 0]
#guard check [1, 0, 4, 3, 0, 1, 4, 3, 0] == [1, 1, 2, 4, 0, 2, 1, 2, 4, 0]
#guard check [1, 1, 4, 2, 0, 1, 4, 3, 0] == [1, 1, 3, 0, 0, 2, 1, 3, 0, 0]
#guard check [1, 0, 1, 0, 0, 1, 4, 3, 0] == [1, 1, 2, 1, 0, 0, 1, 2, 1, 0]
#guard check [1, 0, 0, 0, 1, 1, 0, 0, 2] == [1, 1, 1, 0, 1, 0, 1, 1, 0, 1]
#guard check [1, 0, 0, 0, 1, 1, 0, 0, 3] == [1, 1, 1, 0, 1, 0, 1, 1, 0, 1]

end Orca.Join
