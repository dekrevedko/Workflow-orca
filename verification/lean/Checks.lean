import Orca.Dag
import Lean.Util.CollectAxioms
import Lean.Elab.Command

open Orca.Dag

-- Audit the transitive dependencies of the public guarantees.
run_cmd do
  for decl in [``valid_rows_of_validate, ``rank_of_validate, ``acyclic_of_validate, ``validate_of_rank,
      ``validate_iff_acyclic, ``validate_iff] do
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
