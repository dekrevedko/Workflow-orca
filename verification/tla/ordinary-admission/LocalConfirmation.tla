------------------------- MODULE LocalConfirmation -------------------------
EXTENDS Naturals

\* One host, one attempt, two possible dispatches, one start per three ticks.
\* Eligibility expires at the second tick. A delayed reply cannot reset it.
Ids == 1..2
Interval == 3
Validity == 2
Deadline == 7
VARIABLES now, phase, id, slot, sampled, observed, charges, nextStart, entered, allowed
vars == <<now, phase, id, slot, sampled, observed, charges, nextStart, entered, allowed>>

Init ==
    /\ now = 0 /\ phase = "Pending" /\ id = 1 /\ slot = 1
    /\ sampled = <<0, Deadline>> /\ observed = <<0, 0>> /\ charges = <<0, 0>>
    /\ nextStart = 0 /\ entered = {} /\ allowed = FALSE

\* The local slot and its tentative start remain unavailable throughout
\* uncertainty. Rejection releases both. A confirmed start is irreversible.
Confirm(d, committed) ==
    /\ phase = "Pending" /\ id = d
    /\ observed' = [observed EXCEPT ![d] = now]
    /\ charges' = [charges EXCEPT ![d] = IF committed THEN 1 ELSE 0]
    /\ nextStart' = IF committed THEN now + Interval ELSE nextStart
    /\ phase' = IF committed THEN "Confirmed" ELSE "Done"
    /\ slot' = IF committed THEN d ELSE 0
    /\ UNCHANGED <<now, id, sampled, entered, allowed>>

\* The clock can also advance between receiving the confirmation and entry.
Check(d) ==
    /\ phase = "Confirmed" /\ id = d
    /\ LET fresh == now < sampled[d] + Validity /\ now < Deadline
       IN /\ entered' = IF fresh THEN entered \cup {d} ELSE entered
          /\ phase' = IF fresh \/ d = 2 THEN "Done" ELSE "Recheck"
    \* Bodies return immediately here. The main model checks physical retention.
    /\ slot' = 0
    /\ UNCHANGED <<now, id, sampled, observed, charges, nextStart, allowed>>

\* Re-evaluation can refuse a replacement. Admission still needs the
\* original live attempt and a free rolling window, even if policy allows.
Recheck(allow) ==
    /\ phase = "Recheck" /\ slot = 0
    /\ now >= nextStart \/ now = Deadline
    /\ allowed' = allow
    /\ IF allow /\ now < Deadline
       THEN /\ phase' = "Pending" /\ id' = 2 /\ slot' = 2
            /\ sampled' = [sampled EXCEPT ![2] = now]
       ELSE /\ phase' = "Done" /\ UNCHANGED <<id, slot, sampled>>
    /\ UNCHANGED <<now, observed, charges, nextStart, entered>>

Replay(d) ==
    /\ charges[d] = 1
    /\ UNCHANGED vars

Tick == /\ now < Deadline /\ now' = now + 1
        /\ UNCHANGED <<phase, id, slot, sampled, observed, charges, nextStart, entered, allowed>>

Decide == \/ \E d \in Ids : Check(d) \/ \E c \in BOOLEAN : Confirm(d, c)
          \/ \E allow \in BOOLEAN : Recheck(allow)
Next == Tick \/ Decide \/ \E d \in Ids : Replay(d)
Spec == Init /\ [][Next]_vars /\ WF_vars(Tick) /\ WF_vars(Decide)

Reservation ==
    /\ slot = (IF phase \in {"Pending", "Confirmed"} THEN id ELSE 0)
    /\ (phase = "Confirmed" => charges[id] = 1)
    /\ (phase = "Pending" => charges[id] = 0)
    /\ (entered # {} => phase = "Done")

Window ==
    /\ nextStart = (IF charges[2] = 1 THEN observed[2] + Interval
                     ELSE IF charges[1] = 1 THEN observed[1] + Interval ELSE 0)
    /\ (id = 2 => allowed /\ charges[1] = 1 /\ sampled[2] >= observed[1] + Interval
                                 /\ sampled[2] < Deadline /\ sampled[2] <= now)

EntrySafety ==
    [][ /\ \A d \in Ids :
              /\ (d \in (entered' \ entered) =>
                    phase = "Confirmed" /\ d = id /\ charges[d] = 1 /\
                    now < sampled[d] + Validity /\ now < Deadline)
              /\ (charges[d] = 1 => charges'[d] = 1 /\ observed'[d] = observed[d])
              /\ (phase = "Confirmed" /\ id = d /\ phase' # phase /\
                  now < sampled[d] + Validity /\ now < Deadline => d \in entered')
        /\ (phase = "Confirmed" /\ phase' # phase /\ id = 1 /\
            sampled[1] + Validity <= now /\ now < Deadline => phase' = "Recheck")
        /\ (phase = "Recheck" /\ phase' = "Pending" => sampled'[2] = now)
      ]_vars

Progress == <> (phase = "Done")
=============================================================================
