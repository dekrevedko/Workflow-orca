import Orca.Recovery
import Orca.Fence
import Orca.Join

namespace Orca.Execution

open Orca.Scheduler

inductive Purpose where
  | admission | childJoin | cancellation
  deriving DecidableEq, Repr

/-- A child fact has already passed the authoritative history and occurrence binding checks. -/
inductive Mutation where
  | admit (ordinal : Nat) (invalid : Bool)
  | join (ordinal : Nat) (fact : Join.Fact)
  | cancel
  deriving Repr

def Mutation.purpose : Mutation → Purpose
  | .admit .. => .admission
  | .join .. => .childJoin
  | .cancel => .cancellation

/-- Acquire models a fresh head request. Number requests in strictly increasing grant order. -/
inductive Action where
  | acquire (sample owner request : Nat) (purpose : Purpose)
  | renew (sample : Nat) (ticket : Fence.Ticket)
  | release (sample : Nat) (ticket : Fence.Ticket)
  | write (sample : Nat) (ticket : Fence.Ticket) (expectedVersion : Nat) (mutation : Mutation)
  | recover (prefixLength : Nat)
  deriving Repr

inductive Reject where
  | busy | staleFence | spentFence | wrongPurpose | staleVersion
  | inadmissible | joinConflict | invalidJournal
  deriving DecidableEq, Repr

inductive Reply where
  | granted (ticket : Fence.Ticket)
  | renewed | released
  | committed (version : Nat)
  | existing (version : Nat)
  | recovered
  | rejected (reason : Reject)
  deriving DecidableEq, Repr

/-- The reducer projects node state. The same durable entry retains the full joined fact
    projection needed to recognize the winner after its original turn has gone away. -/
structure Entry where
  record : Recovery.Record
  joined : Option (Nat × Join.Joined) := none
  deriving DecidableEq, Repr

structure State where
  deps : List (List Nat)
  limit : Nat
  snapshot : Recovery.Snapshot
  fence : Fence.State
  purpose : Option Purpose
  journal : List Entry
  deriving Repr

def State.records (s : State) : List Recovery.Record :=
  s.journal.map Entry.record

def findJoined (journal : List Entry) (ordinal : Nat) : Option Join.Joined :=
  journal.findSome? fun entry => do
    let (target, joined) ← entry.joined
    if target = ordinal then some joined else none

def State.savedJoin (s : State) (ordinal : Nat) : Option Join.Joined :=
  findJoined s.journal ordinal

def nextRecord (head : Recovery.Snapshot) (time : Int) (event : Recovery.Event) :
    Recovery.Record :=
  ⟨head.runId, head.version + 1, time, event⟩

/-- A command that leaves no live nodes closes the run inside the same append. -/
def close (deps : List (List Nat)) (head : Recovery.Snapshot) :
    Option (List Entry × Recovery.Snapshot) :=
  if head.nodes.all (fun node => !(Recovery.live node)) then
    let terminal := nextRecord head head.updatedAt .terminal
    match Recovery.apply deps (some head) terminal with
    | some (some closed) => some ([⟨terminal, none⟩], closed)
    | _ => none
  else some ([], head)

def create (deps : List (List Nat)) (limit runId : Nat) (time : Int) : Option State := do
  if limit = 0 then none else
  let first : Recovery.Record := ⟨runId, 1, time, .created⟩
  let some head ← Recovery.apply deps none first | none
  let (suffix, snapshot) ← close deps head
  pure ⟨deps, limit, snapshot, { version := snapshot.version }, none, ⟨first, none⟩ :: suffix⟩

structure Planned where
  event : Recovery.Event
  joined : Option (Nat × Join.Joined) := none
  deriving Repr

def childOutcome : Join.NodeState → Recovery.ChildOutcome
  | .succeeded => .succeeded
  | .failed => .failed
  | .cancelled => .cancelled

/-- An existing child is resolved before the write gate using the committed winner. -/
def prepare (s : State) : Mutation → Except Reply Planned
  | .admit ordinal invalid =>
    if admitPrepared s.snapshot.deps s.snapshot.nodes s.snapshot.state s.limit ordinal invalid then
      .ok ⟨if invalid then .mappingFailed ordinal else .inputAdmitted ordinal, none⟩
    else .error (.rejected .inadmissible)
  | .join ordinal fact =>
    let barrier := decide (s.snapshot.state = .cancellationRequested)
    match s.savedJoin ordinal with
    | some saved =>
      match (Join.handle ⟨barrier, [saved]⟩ fact).1 with
      | .existing => .error (.existing s.snapshot.version)
      | _ => .error (.rejected .joinConflict)
    | none =>
      match Join.handle ⟨barrier, []⟩ fact with
      | (.committed, { history := joined :: _, .. }) =>
        .ok ⟨.childJoined ordinal (childOutcome joined.state), some (ordinal, joined)⟩
      | _ => .error (.rejected .inadmissible)
  | .cancel =>
    if s.snapshot.state = .running then .ok ⟨.cancellationRequested, none⟩
    else if s.snapshot.state = .cancellationRequested || Recovery.terminalRun s.snapshot.state then
      .error (.existing s.snapshot.version)
    else .error (.rejected .inadmissible)

/-- Construct the next state for a plan that has passed the write gate. -/
def append (s : State) (sample : Nat) (ticket : Fence.Ticket) (plan : Planned) : Option State := do
  let record := nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample)) plan.event
  let some head ← Recovery.apply s.deps (some s.snapshot) record | none
  let (suffix, snapshot) ← close s.deps head
  let fence := Fence.step s.fence sample (.append ticket)
  -- A turn can spend one append on two records, so the version is the resulting stream head.
  pure { s with
    snapshot
    fence := { fence with version := snapshot.version }
    journal := s.journal ++ ⟨record, plan.joined⟩ :: suffix }

def write (s : State) (sample : Nat) (ticket : Fence.Ticket) (expectedVersion : Nat)
    (mutation : Mutation) : Reply × State :=
  match prepare s mutation with
  | .error reply => (reply, s)
  | .ok plan =>
    if expectedVersion ≠ s.snapshot.version then (.rejected .staleVersion, s)
    else
      match Fence.reply s.fence sample ticket with
      | .stale => (.rejected .staleFence, s)
      | .spent => (.rejected .spentFence, s)
      | .committed _ =>
        if s.purpose ≠ some mutation.purpose then (.rejected .wrongPurpose, s)
        else
          match append s sample ticket plan with
          | none => (.rejected .inadmissible, s)
          | some next => (.committed next.snapshot.version, next)

def recover (s : State) (prefixLength : Nat) : Reply × State :=
  let records := s.records
  match Recovery.recover s.deps (records.take prefixLength) (records.drop prefixLength) with
  | some (some snapshot) => (.recovered, { s with snapshot })
  | _ => (.rejected .invalidJournal, s)

def step (s : State) : Action → Reply × State
  | .acquire sample owner request purpose =>
    if Recovery.terminalRun s.snapshot.state || decide (request ≤ s.fence.current.request) then
      (.rejected .inadmissible, s) else
    let fence := Fence.step s.fence sample (.acquire owner request)
    if fence.current = s.fence.current then (.rejected .busy, { s with fence })
    else (.granted fence.current, { s with fence, purpose := some purpose })
  | .renew sample ticket =>
    let fence := Fence.step s.fence sample (.renew ticket)
    let reply := if Fence.live { s.fence with clock := fence.clock } ticket then .renewed
      else .rejected .staleFence
    (reply, { s with fence })
  | .release sample ticket =>
    let fence := Fence.step s.fence sample (.release ticket)
    let reply := if s.fence.current = ticket then .released else .rejected .staleFence
    (reply, { s with fence })
  | .write sample ticket expectedVersion mutation => write s sample ticket expectedVersion mutation
  | .recover prefixLength => recover s prefixLength

def run (s : State) (actions : List Action) : State :=
  actions.foldl (fun current action => (step current action).2) s

def ReplayConsistent (s : State) : Prop :=
  Recovery.replay s.deps s.records = some (some s.snapshot)

inductive Reachable : State → Prop where
  | created {deps limit runId time state} : create deps limit runId time = some state → Reachable state
  | advanced {state} (action : Action) : Reachable state → Reachable (step state action).2

theorem close_details {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot)) :
    (suffix = [] ∧ snapshot = head) ∨
      (suffix = [⟨nextRecord head head.updatedAt .terminal, none⟩] ∧
        Recovery.apply deps (some head) (nextRecord head head.updatedAt .terminal) =
          some (some snapshot)) := by
  unfold close at closed
  split at closed
  · cases applied : Recovery.apply deps (some head) (nextRecord head head.updatedAt .terminal) with
    | none => simp [applied] at closed
    | some result =>
      cases result with
      | none => simp [applied] at closed
      | some result =>
        simp [applied] at closed
        exact Or.inr ⟨closed.1.symm, by rw [closed.2]⟩
  · simp at closed
    exact Or.inl ⟨closed.1, closed.2.symm⟩

theorem close_replay {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot)) :
    Recovery.replayFrom deps (some head) (suffix.map Entry.record) = some (some snapshot) := by
  rcases close_details closed with ⟨rfl, rfl⟩ | ⟨rfl, terminal⟩
  · rfl
  · change (Recovery.apply deps (some head) (nextRecord head head.updatedAt .terminal)).bind
      (fun next => some next) = some (some snapshot)
    rw [terminal]
    rfl

theorem append_details {s next : State} {sample : Nat} {ticket : Fence.Ticket} {plan : Planned}
    (appended : append s sample ticket plan = some next) :
    let record := nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample)) plan.event
    ∃ head suffix,
      Recovery.apply s.deps (some s.snapshot) record = some (some head) ∧
      close s.deps head = some (suffix, next.snapshot) ∧
      next = { s with
        snapshot := next.snapshot
        fence := { Fence.step s.fence sample (.append ticket) with version := next.snapshot.version }
        journal := s.journal ++ ⟨record, plan.joined⟩ :: suffix } := by
  dsimp only
  unfold append at appended
  dsimp only at appended
  cases applied : Recovery.apply s.deps (some s.snapshot)
      (nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample)) plan.event) with
  | none => rw [applied] at appended; contradiction
  | some result =>
    cases result with
    | none => rw [applied] at appended; contradiction
    | some head =>
      rw [applied] at appended
      simp only [bind, Option.bind] at appended
      cases closed : close s.deps head with
      | none => rw [closed] at appended; contradiction
      | some pair =>
        obtain ⟨suffix, snapshot⟩ := pair
        rw [closed] at appended
        have same := Option.some.inj appended
        subst next
        exact ⟨head, suffix, rfl, closed, rfl⟩

theorem append_records {s next : State} {sample : Nat} {ticket : Fence.Ticket} {plan : Planned}
    (appended : append s sample ticket plan = some next) :
    ∃ head suffix,
      let record := nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample)) plan.event
      Recovery.apply s.deps (some s.snapshot) record = some (some head) ∧
      close s.deps head = some (suffix, next.snapshot) ∧
      next.journal = s.journal ++ ⟨record, plan.joined⟩ :: suffix ∧ next.deps = s.deps := by
  obtain ⟨head, suffix, applied, closed, frame⟩ := append_details appended
  have sameGraph := congrArg State.deps frame
  exact ⟨head, suffix, applied, closed, congrArg State.journal frame, sameGraph⟩

theorem append_replay {s next : State} {sample : Nat} {ticket : Fence.Ticket} {plan : Planned}
    (appended : append s sample ticket plan = some next) :
    ∃ entries : List Entry, entries ≠ [] ∧ next.journal = s.journal ++ entries ∧
      next.deps = s.deps ∧
      Recovery.replayFrom s.deps (some s.snapshot) (entries.map Entry.record) =
        some (some next.snapshot) := by
  obtain ⟨head, suffix, applied, closed, frame⟩ := append_details appended
  let record := nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample)) plan.event
  have sameGraph := congrArg State.deps frame
  refine ⟨⟨record, plan.joined⟩ :: suffix, by simp, congrArg State.journal frame, sameGraph, ?_⟩
  change (Recovery.apply s.deps (some s.snapshot) record).bind
    (fun checkpoint => Recovery.replayFrom s.deps checkpoint (suffix.map Entry.record)) =
      some (some next.snapshot)
  rw [applied]
  exact close_replay closed

private theorem prepare_refuses_commit {s : State} {mutation : Mutation}
    {reply : Reply} (refused : prepare s mutation = .error reply) (version : Nat) :
    reply ≠ .committed version := by
  cases mutation with
  | admit ordinal invalid =>
    simp only [prepare] at refused
    split at refused <;> simp_all <;> subst reply <;> simp
  | join ordinal fact =>
    simp only [prepare] at refused
    split at refused <;> split at refused <;> simp_all <;> subst reply <;> simp
  | cancel =>
    simp only [prepare] at refused
    split at refused
    · contradiction
    · split at refused <;> simp_all <;> subst reply <;> simp

theorem write_cases (s : State) (sample : Nat) (ticket : Fence.Ticket)
    (expectedVersion : Nat) (mutation : Mutation) :
    let result := write s sample ticket expectedVersion mutation
    (result.2 = s ∧ ∀ version, result.1 ≠ .committed version) ∨
      ∃ plan,
        prepare s mutation = .ok plan ∧ expectedVersion = s.snapshot.version ∧
        Fence.reply s.fence sample ticket = .committed (s.fence.version + 1) ∧
        s.purpose = some mutation.purpose ∧
        append s sample ticket plan = some result.2 ∧ result.1 = .committed result.2.snapshot.version := by
  dsimp only
  cases prepared : prepare s mutation with
  | error reply =>
    exact Or.inl ⟨by simp [write, prepared],
      by simpa [write, prepared] using prepare_refuses_commit prepared⟩
  | ok plan =>
    by_cases version : expectedVersion = s.snapshot.version
    · cases fence : Fence.reply s.fence sample ticket with
      | stale => simp [write, prepared, version, fence]
      | spent => simp [write, prepared, version, fence]
      | committed value =>
        have valueEq : value = s.fence.version + 1 := by
          unfold Fence.reply at fence
          split at fence
          · split at fence <;> simp_all
          · contradiction
        by_cases purpose : s.purpose = some mutation.purpose
        · cases appended : append s sample ticket plan with
          | none => simp [write, prepared, version, fence, purpose, appended]
          | some next =>
            right
            refine ⟨plan, rfl, version, congrArg Fence.WriteReply.committed valueEq, purpose, ?_, ?_⟩
            · simp [write, prepared, version, fence, purpose, appended]
            · simp [write, prepared, version, fence, purpose, appended]
        · simp [write, prepared, version, fence, purpose]
    · simp [write, prepared, version]

theorem recover_eq (s : State) (prefixLength : Nat) (consistent : ReplayConsistent s) :
    recover s prefixLength = (.recovered, s) := by
  unfold ReplayConsistent at consistent
  unfold recover
  dsimp only
  rw [Recovery.recover_eq_replay, List.take_append_drop, consistent]

private theorem replay_append {deps : List (List Nat)} {before after : Recovery.Snapshot}
    {beforeRecords suffix : List Recovery.Record}
    (consistent : Recovery.replay deps beforeRecords = some (some before))
    (replayed : Recovery.replayFrom deps (some before) suffix = some (some after)) :
    Recovery.replay deps (beforeRecords ++ suffix) = some (some after) := by
  rw [← Recovery.recover_eq_replay]
  unfold Recovery.recover
  rw [consistent]
  exact replayed

theorem step_replay {s : State} (consistent : ReplayConsistent s) (action : Action) :
    let next := (step s action).2
    ∃ entries : List Entry, next.journal = s.journal ++ entries ∧ next.deps = s.deps ∧
      Recovery.replayFrom s.deps (some s.snapshot) (entries.map Entry.record) =
        some (some next.snapshot) := by
  dsimp only
  cases action with
  | acquire sample owner request purpose =>
    simp only [step]
    split
    · exact ⟨[], by simp, by trivial, rfl⟩
    · split <;> exact ⟨[], by simp, by trivial, rfl⟩
  | renew sample ticket => exact ⟨[], by simp [step], rfl, rfl⟩
  | release sample ticket => exact ⟨[], by simp [step], rfl, rfl⟩
  | write sample ticket version mutation =>
    rcases write_cases s sample ticket version mutation with ⟨same, _⟩ |
      ⟨plan, _, _, _, _, appended, _⟩
    · simp only [step, same]
      exact ⟨[], by simp, by trivial, rfl⟩
    · obtain ⟨entries, _, journal, deps, replayed⟩ := append_replay appended
      exact ⟨entries, journal, deps, replayed⟩
  | recover prefixLength =>
    simp only [step, recover_eq s prefixLength consistent]
    exact ⟨[], by simp, by trivial, rfl⟩

theorem create_details {deps : List (List Nat)} {limit runId : Nat} {time : Int} {s : State}
    (created : create deps limit runId time = some s) :
    let first : Recovery.Record := ⟨runId, 1, time, .created⟩
    ∃ head suffix, 0 < limit ∧ Recovery.apply deps none first = some (some head) ∧
      close deps head = some (suffix, s.snapshot) ∧
      s = ⟨deps, limit, s.snapshot, { version := s.snapshot.version }, none, ⟨first, none⟩ :: suffix⟩ := by
  unfold create at created
  split at created
  · contradiction
  · rename_i positive
    dsimp only at created ⊢
    cases applied : Recovery.apply deps none ⟨runId, 1, time, .created⟩ with
    | none => rw [applied] at created; contradiction
    | some result =>
      cases result with
      | none => rw [applied] at created; contradiction
      | some head =>
        rw [applied] at created
        simp only [bind, Option.bind] at created
        cases closed : close deps head with
        | none => rw [closed] at created; contradiction
        | some pair =>
          obtain ⟨suffix, snapshot⟩ := pair
          rw [closed] at created
          have same := Option.some.inj created
          subst s
          exact ⟨head, suffix, Nat.pos_of_ne_zero positive, rfl, closed, rfl⟩

theorem create_replay {deps : List (List Nat)} {limit runId : Nat} {time : Int} {s : State}
    (created : create deps limit runId time = some s) : ReplayConsistent s := by
  obtain ⟨head, suffix, _, applied, closed, frame⟩ := create_details created
  have graph := congrArg State.deps frame
  have journal := congrArg State.journal frame
  unfold ReplayConsistent State.records
  rw [graph, journal]
  change (Recovery.apply deps none ⟨runId, 1, time, .created⟩).bind
    (fun checkpoint => Recovery.replayFrom deps checkpoint (suffix.map Entry.record)) =
      some (some s.snapshot)
  rw [applied]
  exact close_replay closed

theorem step_preserves_replay {s : State} (consistent : ReplayConsistent s) (action : Action) :
    ReplayConsistent (step s action).2 := by
  obtain ⟨entries, journal, deps, replayed⟩ := step_replay consistent action
  unfold ReplayConsistent State.records at *
  rw [journal, deps, List.map_append]
  exact replay_append consistent replayed

/-- The current snapshot agrees with full replay after every finite history from creation. -/
theorem reachable_replay {s : State} (reachable : Reachable s) : ReplayConsistent s := by
  induction reachable with
  | created created => exact create_replay created
  | advanced action _ replayed => exact step_preserves_replay replayed action

theorem run_reachable {s : State} (reachable : Reachable s) (actions : List Action) :
    Reachable (run s actions) := by
  induction actions generalizing s with
  | nil => exact reachable
  | cons action rest ih => exact ih (.advanced action reachable)

theorem history_replay {s : State} (reachable : Reachable s) (actions : List Action) :
    ReplayConsistent (run s actions) :=
  reachable_replay (run_reachable reachable actions)

/-- Recovery restores the same snapshot and leaves the journal, turn and configuration intact. -/
theorem recovery_is_read_only {s : State} (reachable : Reachable s) (prefixLength : Nat) :
    step s (.recover prefixLength) = (.recovered, s) :=
  recover_eq s prefixLength (reachable_replay reachable)

private theorem step_fence_version {s : State} (consistent : ReplayConsistent s)
    (coherent : s.fence.version = s.snapshot.version) (action : Action) :
    let next := (step s action).2
    next.fence.version = next.snapshot.version := by
  dsimp only
  cases action with
  | acquire sample owner request purpose =>
    have same : (Fence.step s.fence sample (.acquire owner request)).version = s.fence.version := by
      simp only [Fence.step]
      split <;> rfl
    simp only [step]
    split
    · exact coherent
    · split <;> exact same.trans coherent
  | renew sample ticket =>
    have same : (Fence.step s.fence sample (.renew ticket)).version = s.fence.version := by
      simp only [Fence.step]
      split <;> rfl
    exact same.trans coherent
  | release sample ticket =>
    have same : (Fence.step s.fence sample (.release ticket)).version = s.fence.version := by
      simp only [Fence.step]
      split <;> rfl
    exact same.trans coherent
  | write sample ticket version mutation =>
    rcases write_cases s sample ticket version mutation with ⟨same, _⟩ |
      ⟨plan, _, _, _, _, appended, _⟩
    · simpa [step, same] using coherent
    · obtain ⟨_, _, _, _, frame⟩ := append_details appended
      have synced := congrArg (fun state => state.fence.version) frame
      exact synced
  | recover prefixLength => simpa [step, recover_eq s prefixLength consistent] using coherent

/-- Every accepted record has a stream version, even when a single turn appends two. -/
theorem version_coherence {s : State} (reachable : Reachable s) :
    s.fence.version = s.snapshot.version ∧ s.snapshot.version = s.journal.length := by
  have fenceCoherent : s.fence.version = s.snapshot.version := by
    induction reachable with
    | created created =>
      obtain ⟨_, _, _, _, _, frame⟩ := create_details created
      have synced := congrArg (fun state => state.fence.version) frame
      exact synced
    | advanced action before coherent =>
      exact step_fence_version (reachable_replay before) coherent action
  have coordinates := Recovery.replay_coordinates (reachable_replay reachable)
  exact ⟨fenceCoherent, coordinates.2.1.trans (List.length_map _)⟩

theorem reachable_valid_graph {s : State} (reachable : Reachable s) :
    s.snapshot.deps = s.deps ∧ Dag.validate s.deps = true :=
  (Recovery.replay_coordinates (reachable_replay reachable)).2.2

/-- Every committed write uses a live, matching ticket that has not already spent its turn. -/
theorem committed_requires_live {s : State} {sample version resultVersion : Nat}
    {ticket : Fence.Ticket} {mutation : Mutation}
    (committed : (step s (.write sample ticket version mutation)).1 = .committed resultVersion) :
    s.fence.current = ticket ∧ s.fence.active = true ∧
      max s.fence.clock sample < s.fence.expiry ∧ max s.fence.clock sample < s.fence.deadline ∧
      s.fence.used = false := by
  rcases write_cases s sample ticket version mutation with ⟨_, noCommit⟩ |
    ⟨_, _, _, gate, _, _, _⟩
  · exact False.elim (noCommit resultVersion committed)
  · exact Fence.write_requires_live ((Fence.reply_iff_write s.fence sample ticket).mp gate)

private def TurnAdvances (before after : Fence.State) : Prop :=
  before.current.token < after.current.token ∨
    (after.current.token = before.current.token ∧ (before.used = true → after.used = true))

private theorem fence_step_advances (s : Fence.State) (sample : Nat) (action : Fence.Action) :
    TurnAdvances s (Fence.step s sample action) := by
  cases action <;> simp [TurnAdvances, Fence.step] <;> split <;> simp

private theorem turn_advances (s : State) (action : Action) :
    TurnAdvances s.fence (step s action).2.fence := by
  cases action with
  | acquire sample owner request purpose =>
    simp only [step]
    split
    · exact Or.inr ⟨rfl, id⟩
    · split <;> exact fence_step_advances _ _ _
  | renew => exact fence_step_advances _ _ _
  | release => exact fence_step_advances _ _ _
  | recover prefixLength =>
    simp only [step, recover]
    split <;> exact Or.inr ⟨rfl, id⟩
  | write sample ticket version mutation =>
    rcases write_cases s sample ticket version mutation with ⟨same, _⟩ |
      ⟨plan, _, _, _, _, appended, _⟩
    · simp only [step, same]
      exact Or.inr ⟨rfl, id⟩
    · obtain ⟨_, _, _, _, frame⟩ := append_details appended
      have newFence := congrArg State.fence frame
      simp only [step, newFence]
      exact fence_step_advances _ _ _

/-- This ticket is behind the current token or the current token has already committed. -/
def SpentOrReplaced (ticket : Fence.Ticket) (s : State) : Prop :=
  ticket.token < s.fence.current.token ∨ (ticket.token = s.fence.current.token ∧ s.fence.used = true)

theorem spent_or_replaced_survives (s : State) (ticket : Fence.Ticket) (actions : List Action)
    (spent : SpentOrReplaced ticket s) : SpentOrReplaced ticket (run s actions) := by
  induction actions generalizing s with
  | nil => exact spent
  | cons action rest ih =>
    apply ih (step s action).2
    rcases turn_advances s action with advanced | ⟨same, used⟩
    · rcases spent with older | ⟨oldToken, _⟩
      · exact Or.inl (Nat.lt_trans older advanced)
      · exact Or.inl (oldToken ▸ advanced)
    · unfold SpentOrReplaced
      rw [same]
      exact spent.imp_right fun ⟨oldToken, wasUsed⟩ => ⟨oldToken, used wasUsed⟩

/-- A spent or replaced ticket cannot change any state through a write, after any interleaving. -/
theorem spent_or_replaced_cannot_write {s : State} {ticket : Fence.Ticket}
    (spent : SpentOrReplaced ticket s) (actions : List Action) (sample version : Nat)
    (mutation : Mutation) :
    let later := run s actions
    let result := step later (.write sample ticket version mutation)
    result.2 = later ∧ ∀ v, result.1 ≠ .committed v := by
  dsimp only
  rcases write_cases (run s actions) sample ticket version mutation with refused |
    ⟨_, _, _, gate, _, _, _⟩
  · exact refused
  · have stillSpent := spent_or_replaced_survives s ticket actions spent
    obtain ⟨current, _, _, _, unused⟩ := Fence.write_requires_live
      ((Fence.reply_iff_write (run s actions).fence sample ticket).mp gate)
    unfold SpentOrReplaced at stillSpent
    rw [current, unused] at stillSpent
    simp at stillSpent

/-- A successful append spends its ticket even when several records committed atomically. -/
theorem committed_turn_spent {s : State} {sample version resultVersion : Nat}
    {ticket : Fence.Ticket} {mutation : Mutation}
    (committed : (step s (.write sample ticket version mutation)).1 = .committed resultVersion) :
    SpentOrReplaced ticket (step s (.write sample ticket version mutation)).2 := by
  rcases write_cases s sample ticket version mutation with ⟨_, noCommit⟩ |
    ⟨plan, _, _, _, _, appended, _⟩
  · exact False.elim (noCommit resultVersion committed)
  · obtain ⟨current, active, unexpired, beforeDeadline, unused⟩ := committed_requires_live committed
    obtain ⟨_, _, _, _, frame⟩ := append_details appended
    have newFence := congrArg State.fence frame
    simp [SpentOrReplaced, step, newFence, Fence.step, Fence.live, current, active, unexpired,
      beforeDeadline, unused]

theorem committed_turn_cannot_write_again {s : State} {sample version resultVersion : Nat}
    {ticket : Fence.Ticket} {mutation : Mutation}
    (committed : (step s (.write sample ticket version mutation)).1 = .committed resultVersion)
    (actions : List Action) (laterSample laterVersion : Nat) (laterMutation : Mutation) :
    let later := run (step s (.write sample ticket version mutation)).2 actions
    let result := step later (.write laterSample ticket laterVersion laterMutation)
    result.2 = later ∧ ∀ v, result.1 ≠ .committed v :=
  spent_or_replaced_cannot_write (committed_turn_spent committed) actions
    laterSample laterVersion laterMutation

/-- A request for a previously numbered turn never mints a new grant. -/
theorem old_request_is_inadmissible (s : State) (sample owner request : Nat) (purpose : Purpose)
    (old : request ≤ s.fence.current.request) :
    step s (.acquire sample owner request purpose) = (.rejected .inadmissible, s) := by
  simp [step, old]

private theorem grant_advances_token {s : State} {sample owner request : Nat} {purpose : Purpose}
    {ticket : Fence.Ticket}
    (granted : (step s (.acquire sample owner request purpose)).1 = .granted ticket) :
    s.fence.current.token < (step s (.acquire sample owner request purpose)).2.fence.current.token := by
  by_cases terminal : (Recovery.terminalRun s.snapshot.state || decide (request ≤ s.fence.current.request)) = true
  · simp [step, terminal] at granted
  · by_cases same : (Fence.step s.fence sample (.acquire owner request)).current = s.fence.current
    · simp [step, terminal, same] at granted
    · have advanced : s.fence.current.token <
          (Fence.step s.fence sample (.acquire owner request)).current.token := by
        simp only [Fence.step] at same ⊢
        split at same <;> simp_all
      simpa [step, terminal, same] using advanced

/-- Granting a replacement turn prevents the previous ticket from ever committing again. -/
theorem replaced_turn_cannot_write {s : State} {sample owner request : Nat} {purpose : Purpose}
    {ticket : Fence.Ticket}
    (granted : (step s (.acquire sample owner request purpose)).1 = .granted ticket)
    (actions : List Action) (laterSample laterVersion : Nat) (mutation : Mutation) :
    let later := run (step s (.acquire sample owner request purpose)).2 actions
    let result := step later (.write laterSample s.fence.current laterVersion mutation)
    result.2 = later ∧ ∀ v, result.1 ≠ .committed v :=
  spent_or_replaced_cannot_write (Or.inl (grant_advances_token granted)) actions
    laterSample laterVersion mutation

end Orca.Execution
