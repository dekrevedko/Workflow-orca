---------------------------- MODULE DagExecution ----------------------------
EXTENDS Naturals, Sequences, FiniteSets
CONSTANT Mode
Owners == {1, 2}
Ops == {"start", "cancel", "join"}
VARIABLES journal, checkpoint, holder, epoch, pending, expired, down, crashed, receipt, staleWrite
vars == <<journal, checkpoint, holder, epoch, pending, expired, down, crashed, receipt, staleWrite>>

\* One root. Its join and terminal companion are one atomic business step.
Seen(op) == \E i \in 1..Len(journal) : journal[i] = op
Terminal == Seen("join") \/ (Seen("cancel") /\ ~Seen("start"))
Allowed == IF Terminal THEN {}
           ELSE IF ~Seen("start") THEN {"start", "cancel"}
           ELSE IF Seen("cancel") THEN {"join"} ELSE {"cancel", "join"}
Init == /\ journal = <<>> /\ checkpoint = <<>>
        /\ holder = 0 /\ epoch = 0 /\ pending = [p \in Owners |-> <<>>]
        /\ expired = FALSE /\ down = 0 /\ crashed = FALSE
        /\ receipt = "" /\ staleWrite = FALSE

\* Each grant snapshots both the fence and the stream position. An old packet
\* may still arrive after the next grant. A new grant can replace a local packet.
Grant == \E p \in Owners, op \in Allowed :
          /\ holder = 0 /\ p # down
          /\ holder' = p /\ epoch' = epoch + 1
          /\ pending' = [pending EXCEPT ![p] = <<epoch + 1, Len(journal), op>>]
          /\ UNCHANGED <<journal, checkpoint, expired, down, crashed, receipt, staleWrite>>
Expire == /\ holder # 0 /\ ~expired
          /\ holder' = 0 /\ expired' = TRUE
          /\ UNCHANGED <<journal, checkpoint, epoch, pending, down, crashed, receipt, staleWrite>>
Crash == /\ ~crashed
         /\ \E p \in Owners : down' = p
         /\ crashed' = TRUE
         /\ UNCHANGED <<journal, checkpoint, holder, epoch, pending, expired, receipt, staleWrite>>
\* Reopen from durable state. In-flight packets can be delivered after restart.
Restart == /\ down # 0 /\ down' = 0
           /\ checkpoint' = IF Mode = "OldHead" /\ journal # <<>>
                            THEN SubSeq(journal, 1, Len(journal) - 1)
                            ELSE journal
           /\ UNCHANGED <<journal, holder, epoch, pending, expired, crashed, receipt, staleWrite>>

Valid(p) == holder = p /\ pending[p][1] = epoch
Deliver == \E p \in Owners :
            /\ p # down /\ pending[p] # <<>>
            /\ LET op == pending[p][3]
                   accept == /\ (Valid(p) \/ (Mode = "NoFence" /\ holder # 0))
                             /\ pending[p][2] = Len(journal)
                             /\ op \in Allowed
               IN /\ journal' = IF accept THEN Append(journal, op) ELSE journal
                  /\ checkpoint' = IF accept THEN Append(checkpoint, op) ELSE checkpoint
                  /\ staleWrite' = (staleWrite \/ (accept /\ ~Valid(p)))
                  /\ receipt' = IF accept /\ receipt = "" THEN op ELSE receipt
            /\ pending' = [pending EXCEPT ![p] = <<>>]
            /\ holder' = IF p = holder THEN 0 ELSE holder
            /\ UNCHANGED <<epoch, expired, down, crashed>>

\* The first unacknowledged operation can retry even after another owner commits.
Retry == /\ receipt # "" /\ receipt \in Ops
         /\ journal' = IF Mode = "Reappend" THEN Append(journal, receipt) ELSE journal
         /\ receipt' = ""
         /\ UNCHANGED <<checkpoint, holder, epoch, pending, expired, down, crashed, staleWrite>>
Settled == Terminal /\ receipt = "" /\ down = 0 /\ \A p \in Owners : pending[p] = <<>>
Next == Grant \/ Expire \/ Crash \/ Restart \/ Deliver \/ Retry \/ (Settled /\ UNCHANGED vars)
Spec == Init /\ [][Next]_vars
Fair == Spec /\ WF_vars(Grant) /\ WF_vars(Deliver) /\ WF_vars(Restart) /\ WF_vars(Retry)

OneCommit == Cardinality({journal[i] : i \in 1..Len(journal)}) = Len(journal)
FreshOnly == ~staleWrite
CurrentHead == checkpoint = journal
Bounded == epoch <= 4 /\ Len(journal) <= 3 /\ holder \in Owners \cup {0}
NoResurrection == \A i \in 1..Len(journal) :
                   /\ (journal[i] = "start" => i = 1)
                   /\ (journal[i] = "join" => i = Len(journal) /\ journal[1] = "start")
TerminalStable == [][Terminal => UNCHANGED journal]_journal
Progress == <>[]Settled
=============================================================================
