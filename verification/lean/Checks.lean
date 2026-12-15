import Orca.Projection
import Orca.Policy
import Orca.Takeover
import Orca.Delivery
import Orca.Lease
import Orca.Pages
import Orca.Storage
import Orca.Multi
import Orca.Durable
import Orca.Dag
import Orca.Cancellation
import Orca.ExecutionExamples
import Orca.ExecutionSafety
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
      ``Orca.Projection.step,
      ``Orca.Projection.same_trace,
      ``Orca.Policy.cancellation_wins,
      ``Orca.Policy.strict_deadline,
      ``Orca.Policy.bounded_retry,
      ``Orca.Policy.incomplete_blocked,
      ``Orca.Policy.joined_sum,
      ``Orca.Takeover.before_expiry,
      ``Orca.Takeover.replacement_advances,
      ``Orca.Takeover.all_old_attempts_fenced,
      ``Orca.Takeover.terminal_absorbing,
      ``Orca.Delivery.atomic_prefix,
      ``Orca.Delivery.no_orphan,
      ``Orca.Delivery.retry_ambiguous,
      ``Orca.Delivery.lost_ack,
      ``Orca.Lease.conserved,
      ``Orca.Lease.first_winner,
      ``Orca.Lease.no_second_release,
      ``Orca.Lease.quarantine_guard,
      ``Orca.Lease.complete_grant,
      ``Orca.Lease.reconcile_idempotent,
      ``Orca.Pages.stable_page,
      ``Orca.Pages.split_pages,
      ``Orca.Pages.bound_to_owner,
      ``Orca.Storage.anchor_bounds,
      ``Orca.Storage.groups_disjoint,
      ``Orca.Storage.anchor_fixed,
      ``Orca.Storage.pack_roundtrip,
      ``Orca.Storage.ordered_history,
      ``Orca.Storage.latest_matches_replay,
      ``Orca.Multi.restart_suffix,
      ``Orca.Multi.crash_before,
      ``Orca.Multi.lost_reply,
      ``Orca.Multi.accepted_advances,
      ``Orca.Multi.competing_writer_fenced,
      ``Orca.Multi.terminal_stable,
      ``Orca.Multi.valid_history,
      ``Orca.Multi.no_duplicate_visits,
      ``Orca.Multi.complete_in_order,
      ``Orca.Durable.replay_append,
      ``Orca.Durable.checkpoint_recovery,
      ``Orca.Durable.deterministic_replay,
      ``Orca.Durable.count_commits,
      ``Orca.Durable.at_most_once,
      ``Orca.Durable.terminal_exactly_once,
      ``Orca.Durable.stale_after_commit,
      ``Orca.Durable.committed_replay,
      ``Orca.Durable.committed_exactly_once,
      ``Orca.Durable.count_terminal,
      ``Orca.Durable.unique_terminal,
      ``Orca.Durable.terminal_absorbing,
      ``Orca.Cancellation.receipt_precedence,
      ``Orca.Cancellation.changed_intent_conflicts,
      ``Orca.Cancellation.fresh_gate_iff,
      ``Orca.Cancellation.read_write_boundary,
      ``Orca.Dag.valid_rows_of_validate,
      ``Orca.Dag.rank_of_validate,
      ``Orca.Dag.acyclic_of_validate,
      ``Orca.Dag.validate_of_rank,
      ``Orca.Dag.validate_iff_acyclic,
      ``Orca.Dag.validate_iff,
      ``Orca.Execution.close_details,
      ``Orca.Execution.old_request_is_inadmissible,
      ``Orca.Execution.close_replay,
      ``Orca.Execution.append_details,
      ``Orca.Execution.append_records,
      ``Orca.Execution.append_replay,
      ``Orca.Execution.write_cases,
      ``Orca.Execution.recover_eq,
      ``Orca.Execution.step_replay,
      ``Orca.Execution.create_details,
      ``Orca.Execution.create_replay,
      ``Orca.Execution.step_preserves_replay,
      ``Orca.Execution.reachable_replay,
      ``Orca.Execution.run_reachable,
      ``Orca.Execution.history_replay,
      ``Orca.Execution.recovery_is_read_only,
      ``Orca.Execution.version_coherence,
      ``Orca.Execution.reachable_valid_graph,
      ``Orca.Execution.committed_requires_live,
      ``Orca.Execution.spent_or_replaced_survives,
      ``Orca.Execution.spent_or_replaced_cannot_write,
      ``Orca.Execution.committed_turn_spent,
      ``Orca.Execution.committed_turn_cannot_write_again,
      ``Orca.Execution.replaced_turn_cannot_write,
      ``Orca.Execution.history_admission_authorized,
      ``Orca.Execution.child_join_commits_at_most_once,
      ``Orca.Execution.history_preserves_saved_join,
      ``Orca.Execution.history_preserves_terminal_node,
      ``Orca.Execution.history_preserves_terminal_run,
      ``Orca.Execution.cancellation_never_resurrects_work,
      ``Orca.Execution.successful_run_has_all_nodes_succeeded,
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
      ``Orca.Fence.reply_iff_write,
      ``Orca.Fence.retry_preserves_grant,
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
      ``Orca.Scheduler.lowestReady_iff,
      ``Orca.Scheduler.dependenciesSucceeded_iff,
      ``Orca.Scheduler.select_iff,
      ``Orca.Scheduler.selected_unique,
      ``Orca.Scheduler.authorize_respects_capacity,
      ``Orca.Scheduler.cancellation_stops_selection,
      ``Orca.Scheduler.stale_preparation_rejected] do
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
