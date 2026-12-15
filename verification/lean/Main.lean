import Orca.Policy
import Orca.Delivery
import Orca.Storage
import Orca.Multi
import Orca.Durable
import Lean.Data.Json
import Orca.Dag
import Orca.Production
import Orca.Fence
import Orca.Scheduler
import Orca.Join
import Orca.Recovery

open Lean

private def runtime (input : List Int) : Except String (List Int) :=
  match input with
  | 2 :: xs => .ok (Orca.Scheduler.check xs)
  | 3 :: xs => .ok (Orca.Join.check xs)
  | 4 :: xs => .ok (Orca.Recovery.check xs)
  | 5 :: xs => .ok (Orca.Fence.check xs)
  | 21 :: xs => .ok (Orca.Storage.check xs)
  | 25 :: xs => .ok (Orca.Delivery.check xs)
  | 27 :: xs => .ok (Orca.Policy.check xs)
  | 18 :: xs => .ok (Orca.Multi.check xs)
  | 17 :: xs => .ok (Orca.Durable.check xs)
  | 12 :: xs => .ok (Orca.Production.check xs)
  | _ => .error "Expected a known runtime phase"

def main (args : List String) : IO Unit := do
  unless args == [] || args == ["--runtime"] do
    throw (IO.userError "usage: dagcheck [--runtime]")
  let input ← IO.getStdin
  let output ← IO.getStdout
  repeat
    let line ← input.getLine
    if line.isEmpty then break
    let json ← IO.ofExcept (Json.parse line)
    if args.isEmpty then
      let deps ← IO.ofExcept (fromJson? (α := List (List Nat)) json)
      output.putStrLn (toString (Orca.Dag.validate deps))
    else
      let result ← IO.ofExcept ((fromJson? json).bind runtime)
      output.putStrLn (toJson result).compress
    output.flush
