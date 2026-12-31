--------------------------- MODULE OrdinaryAdmission ---------------------------
EXTENDS Naturals, FiniteSets

CONSTANT Distributed
\* Dispatches 1 and 3 are successive owners of the same logical attempt.
\* Job 2 is unrelated. Each budget has one slot and one start per time unit.
Dispatch == 1..3
Scope(d) == IF Distributed \/ d # 3 THEN 1 ELSE 2
Budgets == {Scope(d) : d \in Dispatch}

VARIABLES phase, slot, window, journal, charges, writers, entered, horizon
vars == <<phase, slot, window, journal, charges, writers, entered, horizon>>
Init ==
    /\ phase = [d \in Dispatch |-> IF d = 3 THEN "Idle" ELSE "Due"]
    /\ slot = [s \in Budgets |-> 0]
    /\ window = [s \in Budgets |-> 0]
    /\ journal = [d \in Dispatch |-> "None"]
    /\ charges = [d \in Dispatch |-> 0]
    /\ writers = {}
    /\ entered = {}
    /\ horizon = [d \in Dispatch |-> 0]

Selectable(d) == phase[d] \in {"Due", "Parked"}
Pending(d) == Selectable(d) \/ phase[d] = "Registering"
Free(d) == slot[Scope(d)] = 0 /\ window[Scope(d)] = 0
Eligible(d) ==
    /\ Free(d)
    /\ \A e \in Dispatch : (e < d /\ Scope(e) = Scope(d)) => ~Pending(e)

\* A durable denial publishes an exact wait. A signal may be lost. Fair
\* discovery can still select a parked request when its constraints clear.
Park(d) ==
    /\ phase[d] = "Due" /\ ~Eligible(d)
    /\ phase' = [phase EXCEPT ![d] = "Registering"]
    /\ UNCHANGED <<slot, window, journal, charges, writers, entered, horizon>>

\* Return, expiry or a rate boundary may precede publication. Rechecking
\* eligibility for parked requests models discovery even with no further signal.
PublishWait(d) ==
    /\ phase[d] = "Registering"
    /\ phase' = [phase EXCEPT ![d] = "Parked"]
    /\ UNCHANGED <<slot, window, journal, charges, writers, entered, horizon>>

CancelWait(d) ==
    /\ d # 2 /\ phase[d] \in {"Registering","Parked"}
    /\ phase' = [phase EXCEPT ![d] = "Cancelled"]
    /\ UNCHANGED <<slot, window, journal, charges, writers, entered, horizon>>

Reserve(d) ==
    /\ ~Distributed /\ Selectable(d) /\ Eligible(d)
    /\ phase' = [phase EXCEPT ![d] = "Tentative"]
    /\ slot' = [slot EXCEPT ![Scope(d)] = d]
    /\ UNCHANGED <<window, journal, charges, writers, entered, horizon>>

\* No transaction spans the body. A committed charge counts even before
\* its acknowledgement. A tentative slot excludes other local contenders.
Decide(d, committed, lost) ==
    /\ IF Distributed THEN Selectable(d) /\ Eligible(d) ELSE phase[d] = "Tentative"
    /\ journal[d] = "None"
    /\ phase' = [phase EXCEPT ![d] =
          IF lost THEN "Unknown" ELSE IF committed THEN "Authorized" ELSE "Rejected"]
    /\ journal' = [journal EXCEPT ![d] = IF committed THEN "Yes" ELSE "No"]
    /\ charges' = [charges EXCEPT ![d] = IF committed THEN 1 ELSE 0]
    /\ slot' = [slot EXCEPT ![Scope(d)] =
          IF committed \/ (~Distributed /\ lost) THEN d ELSE 0]
    /\ window' = [window EXCEPT ![Scope(d)] = IF committed THEN d ELSE 0]
    /\ writers' = IF committed THEN writers \cup {d} ELSE writers
    /\ UNCHANGED <<entered, horizon>>

\* The caller proves it never entered. A lost acknowledgement requires
\* looking up the exact decision. A new stop may also prevent first entry.
Resolve(d) ==
    /\ phase[d] \in {"Unknown", "Authorized"}
    /\ phase' = [phase EXCEPT ![d] = IF journal[d] = "Yes" THEN "Withdrawn" ELSE "Rejected"]
    /\ slot' = IF slot[Scope(d)] = d THEN [slot EXCEPT ![Scope(d)] = 0] ELSE slot
    /\ writers' = writers \ {d}
    \* On delayed local confirmation the full interval starts at observation.
    \* This extends the exclusion window without charging a second start.
    /\ window' = IF ~Distributed /\ phase[d] = "Unknown" /\ journal[d] = "Yes"
                 THEN [window EXCEPT ![Scope(d)] = d] ELSE window
    /\ UNCHANGED <<journal, charges, entered, horizon>>

Replay(d) ==
    /\ journal[d] # "None"
    /\ UNCHANGED vars

Enter(d) ==
    /\ phase[d] = "Authorized" /\ d \in writers
    /\ phase' = [phase EXCEPT ![d] = "Running"]
    /\ entered' = entered \cup {d}
    /\ horizon' = [horizon EXCEPT ![d] = IF Distributed THEN 2 ELSE 0]
    /\ UNCHANGED <<slot, window, journal, charges, writers>>

\* A cancellation request can still see physical activity. The irreversible
\* fence removes publication authority and freezes the remaining horizon.
Request(d) ==
    /\ phase[d] = "Running"
    /\ phase' = [phase EXCEPT ![d] = "Requested"]
    /\ UNCHANGED <<slot, window, journal, charges, writers, entered, horizon>>

Fence(d) ==
    /\ phase[d] \in {"Running", "Requested"}
    /\ phase' = [phase EXCEPT ![d] = "Fenced"]
    /\ writers' = writers \ {d}
    /\ UNCHANGED <<slot, window, journal, charges, entered, horizon>>

Activity(d) ==
    /\ Distributed /\ phase[d] \in {"Running", "Requested"} /\ horizon[d] > 0
    /\ horizon' = [horizon EXCEPT ![d] = 2]
    /\ UNCHANGED <<phase, slot, window, journal, charges, writers, entered>>

Tick ==
    /\ window' = [s \in Budgets |-> 0]
    /\ horizon' = [d \in Dispatch |-> IF horizon[d] > 0 THEN horizon[d] - 1 ELSE 0]
    /\ UNCHANGED <<phase, slot, journal, charges, writers, entered>>

LiveBody(d) == phase[d] \in {"Running", "Requested", "Fenced"}
Release(d, expired) ==
    /\ LiveBody(d)
    /\ expired => (Distributed /\ horizon[d] = 0)
    /\ phase' = [phase EXCEPT ![d] = IF expired THEN "Expired" ELSE "Returned"]
    /\ slot' = [slot EXCEPT ![Scope(d)] = 0]
    /\ writers' = writers \ {d}
    /\ horizon' = [horizon EXCEPT ![d] = 0]
    /\ UNCHANGED <<window, journal, charges, entered>>

\* A physically late return can race a different dispatch in the same slot.
Late(d) ==
    /\ phase[d] = "Expired"
    /\ phase' = [phase EXCEPT ![d] = "LateReturn"]
    /\ slot' = IF slot[Scope(d)] = d THEN [slot EXCEPT ![Scope(d)] = 0] ELSE slot
    /\ UNCHANGED <<window, journal, charges, writers, entered, horizon>>

Retry ==
    /\ phase[1] \in {"Withdrawn", "Rejected", "Expired", "LateReturn"} /\ phase[3] = "Idle"
    /\ phase' = [phase EXCEPT ![3] = "Due"]
    /\ UNCHANGED <<slot, window, journal, charges, writers, entered, horizon>>

Serve ==
    \/ Retry
    \/ \E d \in Dispatch :
        \/ Park(d) \/ PublishWait(d) \/ CancelWait(d)
        \/ Reserve(d) \/ Resolve(d) \/ Enter(d)
        \/ Request(d) \/ Fence(d) \/ Release(d, FALSE) \/ Release(d, TRUE)
        \/ \E c,l \in BOOLEAN : Decide(d,c,l)

Next == Serve \/ Tick \/ \E d \in Dispatch : Activity(d) \/ Replay(d) \/ Late(d)
Spec == Init /\ [][Next]_vars /\ WF_vars(Tick) /\ WF_vars(Serve)

Holds(d) ==
    \/ phase[d] \in {"Tentative", "Authorized"} \/ LiveBody(d)
    \/ phase[d] = "Unknown" /\ (~Distributed \/ journal[d] = "Yes")

Conservation ==
    \A s \in Budgets :
        {d \in Dispatch : Scope(d) = s /\ Holds(d)} =
            (IF slot[s] = 0 THEN {} ELSE {slot[s]})
Authority ==
    /\ Cardinality(writers \cap {1,3}) <= 1
    /\ writers = {d \in Dispatch : phase[d] \in {"Authorized","Running","Requested"}
                   \/ (phase[d] = "Unknown" /\ journal[d] = "Yes")}
    /\ \A d \in entered : journal[d] = "Yes"
Accounting ==
    /\ \A d \in Dispatch : charges[d] = (IF journal[d] = "Yes" THEN 1 ELSE 0)
    /\ \A d \in Dispatch : Pending(d) => (journal[d] = "None" /\ d \notin entered)
    /\ \A s \in Budgets : window[s] # 0 => journal[window[s]] = "Yes"

StepSafety ==
    [][ /\ \A d \in Dispatch :
          /\ (phase[d] = "Fenced" => horizon'[d] <= horizon[d])
          /\ (d \notin entered /\ d \in entered' =>
              phase[d] = "Authorized" /\ d \in writers /\ slot[Scope(d)] = d)
          /\ (d \in entered => phase'[d] # "Authorized")
          /\ (phase[d] = "Expired" /\ phase'[d] = "LateReturn" => slot' = slot)
          /\ (phase[d] = "Running" /\ phase'[d] = "Requested" => slot' = slot)
          /\ (journal[d] # "None" => journal'[d] = journal[d])
          /\ (~Distributed /\ phase[d] = "Unknown" /\ phase'[d] = "Withdrawn" =>
              window'[Scope(d)] = d /\ charges'[d] = charges[d])
          /\ (journal[d] # "Yes" /\ journal'[d] = "Yes" =>
              slot'[Scope(d)] = d /\ window'[Scope(d)] = d /\ window[Scope(d)] = 0)
        /\ \A s \in Budgets : window[s] # 0 /\ window'[s] = 0 => Tick
      ]_vars

Progress ==
    <>[](/\ \A s \in Budgets : slot[s] = 0
       /\ \A d \in Dispatch : phase[d] \in {"Idle","Returned","Expired","LateReturn","Withdrawn","Rejected","Cancelled"}
       /\ ~ENABLED Retry)
=============================================================================
