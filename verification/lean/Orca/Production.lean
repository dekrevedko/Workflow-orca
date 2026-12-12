import Orca.Execution

namespace Orca.Production
open Execution

-- The recorded tail has business facts, not physical leases. Give each commit
-- a fresh logical turn, preserving the observed ordering and timestamp.
private def command (kind ordinal : Int) : Option Mutation := do
  if ordinal < 0 then none else
  let i := ordinal.toNat
  match kind with
  | 1 => some (.admit i false)
  | 2 => some (.admit i true)
  | 3 => some (.join i ⟨.completed, none, none⟩)
  | 4 => some (.join i ⟨.failed, none, none⟩)
  | 5 => some (.join i ⟨.cancelled, some .owningDag, none⟩)
  | 6 => if i = 0 then some .cancel else none
  | _ => none

private def replay (s : State) : List Int → Option State
  | [] => some s
  | ticks :: kind :: ordinal :: rest => do
    if ticks < 0 then none else
    let mutation ← command kind ordinal
    let now := ticks.toNat
    let n := s.fence.current.request + 1
    let (.granted ticket, held) := step s (.acquire now n n mutation.purpose) | none
    let (.committed _, written) := step held (.write now ticket s.snapshot.version mutation) | none
    let (.released, released) := step written (.release now ticket) | none
    let (.recovered, recovered) := step released (.recover s.snapshot.version) | none
    replay recovered rest
  | _ => none

private def predict : List Int → Option Recovery.Snapshot
  | limit :: size :: rows => do
    if size < 0 ∨ limit ≤ 0 then none else
    let (deps, commands) ← Scheduler.parseRows size.toNat rows
    let initial ← create deps limit.toNat 1 0
    let final ← replay initial commands
    pure final.snapshot
  | _ => none

def check (xs : List Int) : List Int :=
  match predict xs with
  | none => [-1]
  | some s => [Int.ofNat s.version, s.updatedAt, Int.ofNat s.state.code] ++ s.nodes.map fun n => Int.ofNat n.code

-- Two occupied slots. The later admission finishes first.
#guard check [2,2,0,0, 10,1,0, 12,1,1, 13,3,1] == [4,13,0,2,4]
#guard check [1,2,0,0, 10,1,0, 12,1,1] == [-1]
#guard check [2,2,0,0, 10,1,0, 12,1,1, 13,3,1, 14,3,0] == [6,14,2,4,4]
#guard check [1,1,0, 1,6,0] == [3,1,4,6]
#guard check [1,1,0, 1,1,0, 2,6,0, 3,5,0] == [5,3,4,6]

end Orca.Production
