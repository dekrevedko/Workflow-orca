import Orca.Dag
import Orca.Scheduler
import Orca.Join
import Orca.Recovery
import Orca.Fence
import Lean.Util.CollectAxioms
import Lean.Elab.Command

open Orca.Dag

-- Audit the transitive dependencies of the public guarantees.
run_cmd do
  for decl in [
      ``Orca.Dag.valid_rows_of_validate,
      ``Orca.Dag.rank_of_validate,
      ``Orca.Dag.acyclic_of_validate,
      ``Orca.Dag.validate_of_rank,
      ``Orca.Dag.validate_iff_acyclic,
      ``Orca.Dag.validate_iff,
      ``Orca.Scheduler.lowestReady_iff,
      ``Orca.Scheduler.dependenciesSucceeded_iff,
      ``Orca.Scheduler.select_iff,
      ``Orca.Scheduler.selected_unique,
      ``Orca.Scheduler.authorize_respects_capacity,
      ``Orca.Scheduler.cancellation_stops_selection,
      ``Orca.Scheduler.stale_preparation_rejected,
      ``Orca.Join.independent_first_join,
      ``Orca.Join.owning_first_join_requires_barrier,
      ``Orca.Join.legacy_first_join_requires_running,
      ``Orca.Join.replay_matches_known_iff,
      ``Orca.Join.legacy_cancelled_replay_matches_iff,
      ``Orca.Join.changed_output_rejected,
      ``Orca.Join.replay_preserves_committed_run,
      ``Orca.Join.replay_decision_independent_of_barrier,
      ``Orca.Join.duplicate_after_cancellation,
      ``Orca.Join.at_most_one_join,
      ``Orca.Recovery.recover_eq_replay,
      ``Orca.Recovery.selected_admission,
      ``Orca.Recovery.lower_ready_blocks_admission,
      ``Orca.Recovery.continued_coordinates,
      ``Orca.Recovery.repeated_record_rejected,
      ``Orca.Recovery.terminal_barrier,
      ``Orca.Recovery.replay_coordinates,
      ``Orca.Recovery.replay_preserves_terminal_node,
      ``Orca.Recovery.replay_state_invariants,
      ``Orca.Recovery.cancellation_is_barrier,
      ``Orca.Recovery.cancelling_join_only_updates_child,
      ``Orca.Recovery.terminal_success_requires_all_succeeded,
      ``Orca.Recovery.repeated_barrier_iff,
      ``Orca.Fence.write_requires_live,
      ``Orca.Fence.exclusive,
      ``Orca.Fence.no_second_write,
      ``Orca.Fence.committed_once,
      ``Orca.Fence.old_release,
      ``Orca.Fence.renewal_bound,
      ``Orca.Fence.live_owner_retained,
      ``Orca.Fence.replaced_never_writes,
      ``Orca.Fence.clock_monotone,
      ``Orca.Fence.replay_read_only,
      ``Orca.Fence.reply_iff_write] do
    for ax in ← Lean.collectAxioms decl do
      unless [``propext, ``Quot.sound, ``Classical.choice].contains ax do
        throwError "{decl} depends on unexpected axiom {ax}"

-- These expectations are independent of the C# comparison.
#guard validate []
#guard validate [[]]
#guard validate [[2, 1], [3], [3], []]
#guard validate [[], [0], [], [2]]
#guard !validate [[0]]
#guard !validate [[1]]
#guard !validate [[], [0, 0]]
#guard !validate [[1], [2], [0]]
#guard !validate [[], [0], [3], [2]]
