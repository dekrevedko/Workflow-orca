import Orca.ExecutionSafety

namespace Orca.Execution.Examples
open Scheduler

private def ticket (n : Nat) : Fence.Ticket := ⟨n, n, n⟩
private def completed : Join.Fact := ⟨.completed, none, none⟩
private def cancelled : Join.Fact := ⟨.cancelled, some .owningDag, none⟩

private def check (graph : List (List Nat)) (actions : List Action)
    (phase : RunState) (nodes : List NodeState) (version : Nat) : Bool :=
  match create graph 1 42 0 with
  | none => false
  | some s =>
    let last := run s actions
    decide (last.snapshot.state = phase ∧ last.snapshot.nodes = nodes ∧
      last.snapshot.version = version ∧ last.fence.version = version ∧
      last.journal.length = version ∧
      Recovery.replay graph last.records = some (some last.snapshot))

#guard (create [[1],[0]] 1 42 0).isNone
#guard check [] [] .succeeded [] 2

-- Owner one stalls. At expiry, owner two acquires the turn and the late write loses.
private def takeover : List Action :=
  [.acquire 0 1 1 .admission, .acquire 5 2 2 .admission,
   .write 5 (ticket 1) 1 (.admit 0 false)]

#guard check [[],[0]] takeover .running [.ready, .pending] 1

private def started := takeover ++
  [.write 5 (ticket 2) 1 (.admit 0 false), .recover 1, .release 6 (ticket 2)]

#guard check [[],[0]] (started ++
  [.acquire 7 3 3 .childJoin, .write 7 (ticket 3) 2 (.join 0 completed),
   .release 7 (ticket 3), .recover 2, .acquire 8 4 4 .admission,
   .write 8 (ticket 4) 3 (.admit 1 false), .release 8 (ticket 4),
   .acquire 9 5 5 .childJoin, .write 9 (ticket 5) 4 (.join 1 completed),
   .recover 0]) .succeeded [.succeeded, .succeeded] 6

-- The duplicate command and duplicate delivery each leave the version unchanged.
#guard check [[],[0]] (started ++
  [.acquire 7 3 3 .cancellation, .write 7 (ticket 3) 2 .cancel,
   .write 7 (ticket 3) 3 .cancel, .release 7 (ticket 3), .recover 1,
   .acquire 8 4 4 .childJoin, .write 8 (ticket 4) 3 (.join 0 cancelled),
   .recover 3, .write 9 (ticket 4) 3 (.join 0 cancelled)])
  .cancelled [.cancelled, .cancelled] 5

#guard check [[],[0],[1]]
  [.acquire 0 1 1 .admission, .write 0 (ticket 1) 1 (.admit 0 true), .recover 1]
  .failed [.failed, .dependencyBlocked, .dependencyBlocked] 3

-- Replay an earlier legacy failure across cancellation, recovery and a new owner.
private def adverseReplay : Bool :=
  match create [[], [], [0]] 2 42 0 with
  | none => false
  | some start =>
    let legacy : Join.Fact := ⟨.cancelled, some .legacyUnknown, none⟩

    let actions : List Action :=
      [.acquire 0 1 1 .admission, .write 0 (ticket 1) 1 (.admit 0 false), .release 1 (ticket 1),
       .acquire 1 2 2 .admission, .write 1 (ticket 2) 2 (.admit 1 false), .release 2 (ticket 2),
       .acquire 2 3 3 .childJoin, .write 2 (ticket 3) 3 (.join 0 legacy), .release 3 (ticket 3),
       .acquire 3 4 4 .cancellation, .write 3 (ticket 4) 4 .cancel, .release 4 (ticket 4),
       .recover 3, .acquire 4 5 5 .childJoin]
    let cancelling := run start actions
    let (duplicate, afterDuplicate) := step cancelling (.write 4 (ticket 3) 3 (.join 0 legacy))
    let (conflict, afterConflict) := step afterDuplicate (.write 4 (ticket 3) 3 (.join 0 completed))
    let (lastJoin, terminal) := step afterConflict (.write 4 (ticket 5) 5 (.join 1 completed))
    decide (duplicate = .existing 5 ∧
      conflict = .rejected .joinConflict ∧
      afterConflict.journal = cancelling.journal ∧
      lastJoin = .committed 7 ∧
      terminal.snapshot.state = .cancelled ∧
      terminal.snapshot.nodes = [.failed, .succeeded, .dependencyBlocked] ∧
      terminal.journal.countP (isChildJoin 0) = 1 ∧
      terminal.savedJoin 0 = some ⟨.failed, some .childCancelled, none⟩)

#guard adverseReplay

end Orca.Execution.Examples
