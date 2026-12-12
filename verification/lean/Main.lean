import Lean.Data.Json
import Orca.Dag

open Lean

/-- One graph per line. Invalid input is a protocol error, distinct from a rejected graph. -/
def main : IO Unit := do
  let input ← IO.getStdin
  let output ← IO.getStdout
  repeat
    let line ← input.getLine
    if line.isEmpty then break
    let json ← IO.ofExcept (Json.parse line)
    let deps ← IO.ofExcept (fromJson? (α := List (List Nat)) json)
    output.putStrLn (toString (Orca.Dag.validate deps))
    output.flush
