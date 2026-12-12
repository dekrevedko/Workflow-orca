import Orca.Execution

namespace Orca.Execution

open Orca.Scheduler

private theorem replayFrom_cons (deps : List (List Nat)) (before : Option Recovery.Snapshot)
    (first : Recovery.Record) (rest : List Recovery.Record) :
    Recovery.replayFrom deps before (first :: rest) =
      (Recovery.apply deps before first).bind (fun next => Recovery.replayFrom deps next rest) :=
  rfl

private theorem apply_terminal_projection {deps : List (List Nat)}
    {before after : Recovery.Snapshot} {record : Recovery.Record}
    (event : record.event = .terminal)
    (accepted : Recovery.apply deps (some before) record = some (some after)) :
    after.nodes = before.nodes ∧ after.state = Recovery.terminalState before.state before.nodes := by
  simp only [Recovery.apply, event] at accepted
  split at accepted
  · change ((if before.nodes.all (fun node => !Recovery.live node) then
        some (Recovery.terminalState before.state before.nodes, before.nodes) else none).bind
        (fun (state, nodes) => some (some { before with
          version := record.version, updatedAt := record.timestamp, state := state, nodes := nodes }))) =
      some (some after) at accepted
    split at accepted
    · simp at accepted
      rw [← accepted]
      exact ⟨rfl, rfl⟩
    · simp at accepted
  · simp at accepted

private theorem apply_admission_nodes {deps : List (List Nat)}
    {before after : Recovery.Snapshot} {record : Recovery.Record} {ordinal : Nat}
    (event : record.event = .inputAdmitted ordinal)
    (accepted : Recovery.apply deps (some before) record = some (some after)) :
    after.nodes = before.nodes.set ordinal .startAuthorized := by
  simp only [Recovery.apply, event] at accepted
  split at accepted
  · change ((if before.state = .running ∧ lowestReady before.nodes = some ordinal then
        some (before.state, before.nodes.set ordinal .startAuthorized) else none).bind
        (fun (state, nodes) => some (some { before with
          version := record.version, updatedAt := record.timestamp, state := state, nodes := nodes }))) =
      some (some after) at accepted
    split at accepted
    · simp at accepted
      rw [← accepted]
    · simp at accepted
  · simp at accepted

private theorem terminal_suffix_empty {deps : List (List Nat)}
    {before after : Recovery.Snapshot} {records : List Recovery.Record}
    (terminal : Recovery.terminalRun before.state = true)
    (accepted : Recovery.replayFrom deps (some before) records = some (some after)) :
    records = [] ∧ after = before := by
  cases records with
  | nil => simpa [Recovery.replayFrom, eq_comm] using accepted
  | cons first rest =>
    rw [replayFrom_cons, Recovery.terminal_barrier deps before first terminal] at accepted
    simp at accepted

/-- Work has not returned to Pending, Ready, or StartAuthorized after a cancellation barrier. -/
def NoNewWork (snapshot : Recovery.Snapshot) : Prop :=
  ∀ node ∈ snapshot.nodes, Recovery.beforeCancellation node = false

private theorem cancelling_join_no_new_work {deps : List (List Nat)}
    {before after : Recovery.Snapshot} {record : Recovery.Record} {ordinal : Nat}
    {outcome : Recovery.ChildOutcome} (barrier : before.state = .cancellationRequested)
    (event : record.event = .childJoined ordinal outcome)
    (accepted : Recovery.apply deps (some before) record = some (some after))
    (safe : NoNewWork before) : after.state = .cancellationRequested ∧ NoNewWork after := by
  obtain ⟨state, nodes⟩ := Recovery.cancelling_join_only_updates_child barrier event accepted
  refine ⟨state, ?_⟩
  intro node member
  rw [nodes] at member
  rcases List.mem_or_eq_of_mem_set member with old | rfl
  · exact safe node old
  · cases outcome <;> rfl

/-- Admission authority at the durable commit boundary. -/
structure AuthorizedStart (before after : Recovery.Snapshot) (limit ordinal : Nat) : Prop where
  running : before.state = .running
  positiveLimit : 0 < limit
  ready : before.nodes[ordinal]? = some .ready
  lowest : ∀ lower < ordinal, before.nodes[lower]? ≠ some .ready
  dependencies : ∀ parent ∈ before.deps.getD ordinal [], before.nodes[parent]? = some .succeeded
  available : occupied before.nodes < limit
  authorized : after.nodes[ordinal]? = some .startAuthorized
  consumesSlot : occupied after.nodes = occupied before.nodes + 1
  withinLimit : occupied after.nodes ≤ limit

private theorem authorizedStart_of_selection {before after : Recovery.Snapshot} {limit ordinal : Nat}
    (selected : select before.deps before.nodes before.state limit false = some ordinal)
    (nodes : after.nodes = before.nodes.set ordinal .startAuthorized) :
    AuthorizedStart before after limit ordinal := by
  obtain ⟨running, positiveLimit, ready, lowest, dependencies, allowed⟩ := select_iff.mp selected
  have available : occupied before.nodes < limit := by simpa using allowed
  have authorized : after.nodes[ordinal]? = some .startAuthorized := by
    rw [nodes]
    exact List.getElem?_set_self (List.getElem?_eq_some_iff.mp ready).1
  obtain ⟨consumesSlot, withinLimit⟩ := authorize_respects_capacity selected
  exact ⟨running, positiveLimit, ready, lowest, dependencies, available, authorized,
    nodes ▸ consumesSlot, nodes ▸ withinLimit⟩

private inductive PreparedFrom (s : State) : Mutation → Planned → Prop where
  | admit (ordinal : Nat) (invalid : Bool)
      (selected : select s.snapshot.deps s.snapshot.nodes s.snapshot.state s.limit invalid =
        some ordinal) :
      PreparedFrom s (.admit ordinal invalid)
        ⟨if invalid then .mappingFailed ordinal else .inputAdmitted ordinal, none⟩
  | join (ordinal : Nat) (fact : Join.Fact) (joined : Join.Joined)
      (fresh : s.savedJoin ordinal = none) :
      PreparedFrom s (.join ordinal fact)
        ⟨.childJoined ordinal (childOutcome joined.state), some (ordinal, joined)⟩
  | cancel (running : s.snapshot.state = .running) :
      PreparedFrom s .cancel ⟨.cancellationRequested, none⟩

private theorem prepare_shape {s : State} {mutation : Mutation} {plan : Planned}
    (prepared : prepare s mutation = .ok plan) : PreparedFrom s mutation plan := by
  cases mutation with
  | admit ordinal invalid =>
    simp only [prepare] at prepared
    split at prepared
    · rename_i selected
      cases prepared
      exact .admit ordinal invalid (of_decide_eq_true selected)
    · contradiction
  | join ordinal fact =>
    simp only [prepare] at prepared
    split at prepared
    · split at prepared <;> contradiction
    · rename_i fresh
      split at prepared
      · cases prepared
        exact .join ordinal fact _ fresh
      · contradiction
  | cancel =>
    simp only [prepare] at prepared
    split at prepared
    · rename_i running
      cases prepared
      exact .cancel running
    · split at prepared <;> contradiction

private theorem close_cases {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot)) :
    (suffix = [] ∧ snapshot = head ∧
      head.nodes.all (fun node => !(Recovery.live node)) = false) ∨
    (suffix = [⟨nextRecord head head.updatedAt .terminal, none⟩] ∧
      Recovery.apply deps (some head) (nextRecord head head.updatedAt .terminal) =
        some (some snapshot)) := by
  rcases close_details closed with ⟨rfl, rfl⟩ | terminal
  · refine Or.inl ⟨rfl, rfl, ?_⟩
    cases idle : snapshot.nodes.all (fun node => !(Recovery.live node)) with
    | false => rfl
    | true =>
      have terminalOnly := closed
      simp only [close, idle, ite_true] at terminalOnly
      split at terminalOnly <;> simp at terminalOnly
  · exact Or.inr terminal

private theorem close_preserves_nodes {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot)) :
    snapshot.nodes = head.nodes := by
  rcases close_cases closed with ⟨_, rfl, _⟩ | ⟨_, terminal⟩
  · rfl
  · exact (apply_terminal_projection rfl terminal).1

private theorem close_preserves_cancellation {deps : List (List Nat)}
    {head snapshot : Recovery.Snapshot} {suffix : List Entry}
    (closed : close deps head = some (suffix, snapshot)) (cancelling : head.state = .cancellationRequested) :
    snapshot.state = .cancellationRequested ∨ snapshot.state = .cancelled := by
  rcases close_cases closed with ⟨_, rfl, _⟩ | ⟨_, terminal⟩
  · exact Or.inl cancelling
  · exact Or.inr (by simpa [Recovery.terminalState, cancelling] using
      (apply_terminal_projection rfl terminal).2)

/-- Counts journaled joins by authored occurrence, independent of the owner or fact payload. -/
def isChildJoin (ordinal : Nat) (entry : Entry) : Bool :=
  match entry.record.event with
  | .childJoined target _ => target == ordinal
  | _ => false

private def TracksJoin (entry : Entry) : Prop :=
  match entry.record.event with
  | .childJoined ordinal outcome =>
    ∃ saved, entry.joined = some (ordinal, saved) ∧ childOutcome saved.state = outcome
  | _ => entry.joined = none

private def JoinJournal (s : State) : Prop :=
  (∀ entry ∈ s.journal, TracksJoin entry) ∧
    ∀ ordinal, s.journal.countP (isChildJoin ordinal) ≤ 1

private theorem missing_join_count_zero {s : State} {ordinal : Nat}
    (tracks : ∀ entry ∈ s.journal, TracksJoin entry) (fresh : s.savedJoin ordinal = none) :
    s.journal.countP (isChildJoin ordinal) = 0 := by
  apply List.countP_eq_zero.mpr
  intro entry member current
  have tracked := tracks entry member
  have unmatched := List.findSome?_eq_none_iff.mp fresh entry member
  cases event : entry.record.event <;> simp [isChildJoin, event] at current
  rename_i target outcome
  subst target
  obtain ⟨saved, present, _⟩ := (show ∃ saved, entry.joined = some (ordinal, saved) ∧
      childOutcome saved.state = outcome by simpa [TracksJoin, event] using tracked)
  simp [present] at unmatched

private theorem close_joins_empty {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot)) :
    (∀ entry ∈ suffix, TracksJoin entry) ∧ ∀ ordinal, suffix.countP (isChildJoin ordinal) = 0 := by
  rcases close_details closed with ⟨rfl, _⟩ | ⟨rfl, _⟩ <;>
    simp [TracksJoin, isChildJoin, nextRecord]

private theorem append_join_journal {s next : State} {sample : Nat} {ticket : Fence.Ticket}
    {mutation : Mutation} {plan : Planned}
    (prepared : PreparedFrom s mutation plan) (appended : append s sample ticket plan = some next)
    (invariant : JoinJournal s) : JoinJournal next := by
  obtain ⟨head, suffix, _, closed, journal, _⟩ := append_records appended
  obtain ⟨tracks, once⟩ := invariant
  obtain ⟨closureTracks, closureCount⟩ := close_joins_empty closed
  unfold JoinJournal
  rw [journal, List.forall_mem_append]
  refine ⟨⟨tracks, ?_⟩, ?_⟩
  · simp only [List.forall_mem_cons]
    refine ⟨?_, closureTracks⟩
    cases prepared with
    | admit ordinal invalid _ => cases invalid <;> simp [TracksJoin, nextRecord]
    | join ordinal fact joined fresh => simp [TracksJoin, nextRecord]
    | cancel running => rfl
  · intro ordinal
    simp only [List.countP_append, List.countP_cons, closureCount]
    cases prepared with
    | admit target invalid _ =>
      cases invalid <;> simpa [isChildJoin, nextRecord] using once ordinal
    | join target fact joined fresh =>
      by_cases same : target = ordinal
      · subst target
        simp [missing_join_count_zero tracks fresh, isChildJoin, nextRecord]
      · simpa [isChildJoin, nextRecord, same] using once ordinal
    | cancel running => simpa [isChildJoin, nextRecord] using once ordinal

private theorem step_changes {s : State} (consistent : ReplayConsistent s) (action : Action) :
    let next := (step s action).2
    (next.snapshot = s.snapshot ∧ next.journal = s.journal) ∨
      ∃ sample ticket mutation plan, PreparedFrom s mutation plan ∧
        append s sample ticket plan = some next := by
  dsimp only
  cases action with
  | acquire sample owner request purpose =>
    simp only [step]
    split
    · exact Or.inl ⟨rfl, rfl⟩
    · split <;> exact Or.inl ⟨rfl, rfl⟩
  | renew sample ticket => exact Or.inl ⟨rfl, rfl⟩
  | release sample ticket => exact Or.inl ⟨rfl, rfl⟩
  | write sample ticket version mutation =>
    rcases write_cases s sample ticket version mutation with ⟨same, _⟩ |
      ⟨plan, prepared, _, _, _, appended, _⟩
    · exact Or.inl ⟨congrArg State.snapshot same, congrArg State.journal same⟩
    · exact Or.inr ⟨sample, ticket, mutation, plan, prepare_shape prepared, appended⟩
  | recover prefixLength => simp [step, recover_eq s prefixLength consistent]

private theorem appended_business_record {s next : State}
    {sample : Nat} {ticket : Fence.Ticket} {plan : Planned} {entry : Entry}
    (appended : append s sample ticket plan = some next)
    (written : entry ∈ next.journal.drop s.journal.length)
    (business : entry.record.event ≠ .terminal) :
    ∃ head suffix, Recovery.apply s.deps (some s.snapshot) entry.record = some (some head) ∧
      close s.deps head = some (suffix, next.snapshot) ∧ entry.record.event = plan.event := by
  obtain ⟨head, suffix, applied, closed, journal, _⟩ := append_records appended
  have member : entry ∈ ⟨nextRecord s.snapshot (max s.snapshot.updatedAt (Int.ofNat sample))
      plan.event, plan.joined⟩ :: suffix := by simpa [journal] using written
  rcases List.mem_cons.mp member with rfl | companion
  · exact ⟨head, suffix, applied, closed, rfl⟩
  · rcases close_details closed with ⟨rfl, _⟩ | ⟨rfl, _⟩ <;>
      simp_all [nextRecord]

private theorem admitted_append_authorized {s next : State}
    {sample : Nat} {ticket : Fence.Ticket} {mutation : Mutation} {plan : Planned}
    {entry : Entry} {ordinal : Nat} (prepared : PreparedFrom s mutation plan)
    (appended : append s sample ticket plan = some next)
    (written : entry ∈ next.journal.drop s.journal.length)
    (admission : entry.record.event = .inputAdmitted ordinal) :
    AuthorizedStart s.snapshot next.snapshot s.limit ordinal := by
  obtain ⟨head, suffix, applied, closed, event⟩ :=
    appended_business_record appended written (by simp [admission])
  have planned := event.symm.trans admission
  cases prepared with
  | admit target invalid selected =>
    cases invalid
    · have same : target = ordinal := by simpa using planned
      subst target
      exact authorizedStart_of_selection selected
        ((close_preserves_nodes closed).trans (apply_admission_nodes admission applied))
    · contradiction
  | join target fact joined fresh => contradiction
  | cancel running => contradiction

/-- Every fresh admission anywhere in a history satisfies the scheduler's authority rules. -/
theorem history_admission_authorized {s : State} (reachable : Reachable s) (beforeActions : List Action)
    (action : Action) {entry : Entry} {ordinal : Nat}
    (written : entry ∈ (step (run s beforeActions) action).2.journal.drop (run s beforeActions).journal.length)
    (admission : entry.record.event = .inputAdmitted ordinal) :
    AuthorizedStart (run s beforeActions).snapshot (step (run s beforeActions) action).2.snapshot
      (run s beforeActions).limit ordinal := by
  have consistent := reachable_replay (run_reachable reachable beforeActions)
  rcases step_changes consistent action with ⟨_, journal⟩ |
    ⟨sample, ticket, mutation, plan, prepared, appended⟩
  · simp [journal] at written
  · exact admitted_append_authorized prepared appended written admission

private theorem reachable_join_journal {s : State} (reachable : Reachable s) : JoinJournal s := by
  induction reachable with
  | created created =>
    obtain ⟨head, suffix, _, _, closed, frame⟩ := create_details created
    obtain ⟨tracks, count⟩ := close_joins_empty closed
    have journal := congrArg State.journal frame
    unfold JoinJournal
    rw [journal, List.forall_mem_cons]
    exact ⟨⟨rfl, tracks⟩, fun ordinal => by simp [isChildJoin, count]⟩
  | @advanced state action reachable invariant =>
    rcases step_changes (reachable_replay reachable) action with ⟨_, journal⟩ |
      ⟨sample, ticket, mutation, plan, prepared, appended⟩
    · unfold JoinJournal at *
      simpa only [journal] using invariant
    · exact append_join_journal prepared appended invariant

/-- For one authored child occurrence, the actual journal contains at most one committed join. -/
theorem child_join_commits_at_most_once {s : State} (reachable : Reachable s)
    (actions : List Action) (ordinal : Nat) :
    (run s actions).journal.countP (isChildJoin ordinal) ≤ 1 :=
  (reachable_join_journal (run_reachable reachable actions)).2 ordinal

/-- A saved terminal fact, including output and failure classification, survives every action. -/
theorem history_preserves_saved_join {s : State} (reachable : Reachable s) (actions : List Action)
    {ordinal : Nat} {saved : Join.Joined} (committed : s.savedJoin ordinal = some saved) :
    (run s actions).savedJoin ordinal = some saved := by
  induction actions generalizing s with
  | nil => exact committed
  | cons action rest ih =>
    obtain ⟨entries, journal, _, _⟩ := step_replay (reachable_replay reachable) action
    apply ih (.advanced action reachable)
    unfold State.savedJoin findJoined at committed ⊢
    rw [journal, List.findSome?_append, committed]
    rfl

/-- The reducer's terminal node statuses survive arbitrary subsequent actions. -/
theorem history_preserves_terminal_node {s : State} (reachable : Reachable s) (actions : List Action)
    {ordinal : Nat} {node : NodeState} (saved : s.snapshot.nodes[ordinal]? = some node)
    (terminal : Recovery.live node = false) :
    (run s actions).snapshot.nodes[ordinal]? = some node := by
  induction actions generalizing s with
  | nil => exact saved
  | cons action rest ih =>
    obtain ⟨_, _, _, accepted⟩ := step_replay (reachable_replay reachable) action
    exact ih (.advanced action reachable) (Recovery.replay_preserves_terminal_node accepted saved terminal)

/-- A terminal run keeps both its final snapshot and its complete journal. -/
theorem history_preserves_terminal_run {s : State} (reachable : Reachable s) (actions : List Action)
    (terminal : Recovery.terminalRun s.snapshot.state = true) :
    (run s actions).snapshot = s.snapshot ∧ (run s actions).journal = s.journal := by
  induction actions generalizing s with
  | nil => exact ⟨rfl, rfl⟩
  | cons action rest ih =>
    obtain ⟨entries, journal, _, accepted⟩ := step_replay (reachable_replay reachable) action
    obtain ⟨empty, snapshot⟩ := terminal_suffix_empty terminal accepted
    have noEntries : entries = [] := List.map_eq_nil_iff.mp empty
    have continued := ih (.advanced action reachable) (by simpa only [snapshot] using terminal)
    exact ⟨continued.1.trans snapshot, continued.2.trans (by simpa [noEntries] using journal)⟩

/-- A committed cancellation either remains active or has closed as Cancelled. -/
def CancellationSafe (snapshot : Recovery.Snapshot) : Prop :=
  (snapshot.state = .cancellationRequested ∨ snapshot.state = .cancelled) ∧ NoNewWork snapshot

private theorem close_cancellation_safe {deps : List (List Nat)} {head snapshot : Recovery.Snapshot}
    {suffix : List Entry} (closed : close deps head = some (suffix, snapshot))
    (phase : head.state = .cancellationRequested) (safe : NoNewWork head) :
    CancellationSafe snapshot :=
  ⟨close_preserves_cancellation closed phase,
    by simpa only [NoNewWork, close_preserves_nodes closed] using safe⟩

private theorem step_preserves_cancellation {s : State} (reachable : Reachable s) (action : Action)
    (safe : CancellationSafe s.snapshot) : CancellationSafe (step s action).2.snapshot := by
  obtain ⟨phase, work⟩ := safe
  rcases phase with cancelling | cancelled
  · rcases step_changes (reachable_replay reachable) action with ⟨snapshot, _⟩ |
      ⟨sample, ticket, mutation, plan, prepared, appended⟩
    · rw [snapshot]
      exact ⟨Or.inl cancelling, work⟩
    · obtain ⟨head, suffix, applied, closed, _, _⟩ := append_records appended
      cases prepared with
      | admit ordinal invalid selected =>
        have running := (select_iff.mp selected).1
        rw [cancelling] at running
        contradiction
      | join ordinal fact joined fresh =>
        obtain ⟨phase, newWork⟩ := cancelling_join_no_new_work cancelling rfl applied work
        exact close_cancellation_safe closed phase newWork
      | cancel running => rw [cancelling] at running; contradiction
  · have terminal : Recovery.terminalRun s.snapshot.state = true := by
      simp [cancelled, Recovery.terminalRun]
    have same : (step s action).2.snapshot = s.snapshot :=
      (history_preserves_terminal_run reachable [action] terminal).1
    rw [same]
    exact ⟨Or.inr cancelled, work⟩

private theorem run_preserves_cancellation {s : State} (reachable : Reachable s) (actions : List Action)
    (safe : CancellationSafe s.snapshot) : CancellationSafe (run s actions).snapshot := by
  induction actions generalizing s with
  | nil => exact safe
  | cons action rest ih =>
    exact ih (.advanced action reachable) (step_preserves_cancellation reachable action safe)

/-- After the action that journals cancellation, an arbitrary suffix creates no new work. -/
theorem cancellation_never_resurrects_work {s : State} (reachable : Reachable s)
    (beforeActions : List Action) (action : Action) (afterActions : List Action) {entry : Entry}
    (written : entry ∈ (step (run s beforeActions) action).2.journal.drop (run s beforeActions).journal.length)
    (barrier : entry.record.event = .cancellationRequested) :
    CancellationSafe (run (step (run s beforeActions) action).2 afterActions).snapshot := by
  have currentReachable := run_reachable reachable beforeActions
  refine run_preserves_cancellation (.advanced action currentReachable) afterActions ?_
  rcases step_changes (reachable_replay currentReachable) action with ⟨_, journal⟩ |
    ⟨sample, ticket, mutation, plan, prepared, appended⟩
  · simp [journal] at written
  · obtain ⟨head, suffix, applied, closed, _⟩ :=
      appended_business_record appended written (by simp [barrier])
    obtain ⟨phase, work⟩ := Recovery.cancellation_is_barrier barrier applied
    exact close_cancellation_safe closed phase work

private theorem succeeded_closure {s : State} {deps : List (List Nat)}
    {head : Recovery.Snapshot} {suffix : List Entry}
    (closed : close deps head = some (suffix, s.snapshot)) (consistent : ReplayConsistent s)
    (successful : s.snapshot.state = .succeeded) :
    ∀ node ∈ s.snapshot.nodes, node = .succeeded := by
  rcases close_cases closed with ⟨_, same, nonterminal⟩ | ⟨_, terminal⟩
  · have terminal : Recovery.terminalRun s.snapshot.state = true := by
      simp [successful, Recovery.terminalRun]
    have noLive := (Recovery.replay_state_invariants consistent).2 terminal
    have idle : s.snapshot.nodes.all (fun node => !(Recovery.live node)) = true :=
      List.all_eq_true.mpr (fun node member => by simp [noLive node member])
    rw [← same, idle] at nonterminal
    contradiction
  · exact Recovery.terminal_success_requires_all_succeeded rfl terminal successful

private theorem reachable_success_all_nodes {s : State} (reachable : Reachable s)
    (successful : s.snapshot.state = .succeeded) :
    ∀ node ∈ s.snapshot.nodes, node = .succeeded := by
  induction reachable with
  | created created =>
    obtain ⟨_, _, _, _, closed, _⟩ := create_details created
    exact succeeded_closure closed (reachable_replay (.created created)) successful
  | @advanced state action reachable ih =>
    rcases step_changes (reachable_replay reachable) action with ⟨snapshot, _⟩ |
      ⟨sample, ticket, mutation, plan, prepared, appended⟩
    · simpa only [snapshot] using ih (by simpa only [snapshot] using successful)
    · obtain ⟨_, _, _, closed, _, _⟩ := append_records appended
      exact succeeded_closure closed (reachable_replay (.advanced action reachable)) successful

/-- Success at any history boundary means every node in the reconstructed run succeeded. -/
theorem successful_run_has_all_nodes_succeeded {s : State} (reachable : Reachable s)
    (actions : List Action) (successful : (run s actions).snapshot.state = .succeeded) :
    ∀ node ∈ (run s actions).snapshot.nodes, node = .succeeded :=
  reachable_success_all_nodes (run_reachable reachable actions) successful

end Orca.Execution
