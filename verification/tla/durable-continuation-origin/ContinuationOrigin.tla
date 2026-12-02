------------------------- MODULE ContinuationOrigin -------------------------
EXTENDS Integers
CONSTANTS FenceOrigin, ObserveOwnCommit, AllowBookkeeping
VARIABLES stream, checkpoint, generation, cursor, localGeneration, suffix,
          other, phase, failures, chargedGeneration, ignored
vars == <<stream, checkpoint, generation, cursor, localGeneration, suffix,
          other, phase, failures, chargedGeneration, ignored>>
Init == /\ stream = 0 /\ checkpoint = 0 /\ generation = 0 /\ cursor = 0
        /\ localGeneration = 0 /\ suffix = "none" /\ other = "idle"
        /\ phase = "held" /\ failures = 0 /\ chargedGeneration = -1 /\ ignored = FALSE
Other(kind) ==
    /\ phase = "held" /\ other = "idle" /\ kind \in {"advance", "wake", "bookkeeping"}
    /\ stream' = stream + 1 /\ other' = kind /\ suffix' = kind
    /\ checkpoint' = IF kind = "advance" THEN stream' ELSE checkpoint
    /\ generation' = IF kind = "bookkeeping" THEN generation ELSE generation + 1
    /\ failures' = IF kind = "bookkeeping" THEN failures + 1 ELSE failures
    /\ UNCHANGED <<cursor, localGeneration, phase, chargedGeneration, ignored>>
BookkeepAfterWake ==
    /\ phase = "held" /\ other = "wake"
    /\ stream' = stream + 1 /\ suffix' = "wakeThenBookkeeping" /\ other' = "mixed"
    /\ failures' = failures + 1
    /\ UNCHANGED <<checkpoint, generation, cursor, localGeneration, phase, chargedGeneration, ignored>>
OwnProgress ==
    /\ phase = "held" /\ other = "idle"
    /\ stream' = stream + 1 /\ checkpoint' = stream' /\ generation' = generation + 1
    /\ cursor' = IF ObserveOwnCommit THEN stream' ELSE cursor
    /\ localGeneration' = generation' /\ suffix' = "own" /\ phase' = "own"
    /\ UNCHANGED <<other, failures, chargedGeneration, ignored>>
CanCharge == ~FenceOrigin \/ (checkpoint <= cursor /\ (stream = cursor \/ (AllowBookkeeping /\ suffix = "bookkeeping")))
Fail ==
    /\ phase \in {"held", "own"}
    /\ failures' = IF CanCharge THEN failures + 1 ELSE failures
    /\ chargedGeneration' = IF CanCharge THEN generation ELSE chargedGeneration
    /\ ignored' = ~CanCharge
    /\ phase' = IF phase = "own" THEN "doneOwn" ELSE "done"
    /\ UNCHANGED <<stream, checkpoint, generation, cursor, localGeneration, suffix, other>>
Next == (\E kind \in {"advance", "wake", "bookkeeping"} : Other(kind)) \/ BookkeepAfterWake \/ OwnProgress \/ Fail
        \/ (phase \in {"done", "doneOwn"} /\ UNCHANGED vars)
Spec == Init /\ [][Next]_vars
CorrectGeneration == chargedGeneration = -1 \/ chargedGeneration = localGeneration
OwnFailureCounted == phase = "doneOwn" => failures = 1
ExpectedFailureCount == phase \in {"done", "doneOwn"} =>
    failures = (IF other = "bookkeeping" THEN 2 ELSE IF other = "mixed" THEN 1 ELSE IF other \in {"advance", "wake"} THEN 0 ELSE 1)
NoIgnoredFault == ~ignored
NoOwnFailure == ~(phase = "doneOwn" /\ failures = 1)
=============================================================================
