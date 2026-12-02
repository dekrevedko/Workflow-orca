------------------------- MODULE ContinuationReset -------------------------
EXTENDS Naturals
CONSTANT FenceReset
VARIABLES version, checkpoint, storedFailure, replacementWritten, phase, expected, allowed, clearedOld
vars == <<version, checkpoint, storedFailure, replacementWritten, phase, expected, allowed, clearedOld>>
\* A already succeeded at/observed stream0. Its older unresolved failure is still F0.
Init == /\ version = 0 /\ checkpoint = 0 /\ storedFailure = "F0"
        /\ replacementWritten = FALSE /\ phase = "read" /\ expected = 0
        /\ allowed = FALSE /\ clearedOld = FALSE
Replacement(advance) ==
    /\ ~replacementWritten /\ phase \in {"read", "append"}
    /\ version' = version + 1 /\ checkpoint' = IF advance THEN version' ELSE checkpoint
    /\ storedFailure' = "F1" /\ replacementWritten' = TRUE
    /\ UNCHANGED <<phase, expected, allowed, clearedOld>>
Read == /\ phase = "read" /\ expected' = version
        /\ allowed' = (~FenceReset \/ version = 0)
        /\ phase' = "append"
        /\ UNCHANGED <<version, checkpoint, storedFailure, replacementWritten, clearedOld>>
Reset == /\ phase = "append"
         /\ storedFailure' = IF allowed /\ expected = version THEN "None" ELSE storedFailure
         /\ clearedOld' = (storedFailure = "F0" /\ allowed /\ expected = version)
         /\ version' = IF allowed /\ expected = version THEN version + 1 ELSE version
         /\ phase' = "done"
         /\ UNCHANGED <<checkpoint, replacementWritten, expected, allowed>>
Next == Read \/ Reset \/ (\E advance \in BOOLEAN : Replacement(advance))
        \/ (phase = "done" /\ UNCHANGED vars)
Spec == Init /\ [][Next]_vars
PreserveReplacement == replacementWritten => storedFailure = "F1"
SuccessfulCurrentResetClearsOld == phase = "done" /\ ~replacementWritten => storedFailure = "None" /\ clearedOld
NoLawfulReset == ~clearedOld
=============================================================================
