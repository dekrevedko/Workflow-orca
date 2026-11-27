------------------------ MODULE AttemptElectionContract ------------------------
EXTENDS Naturals, Sequences

\* Oracle uses raw visits, never the implementation's election branch or guard.
Decisive(v) == v.source # "timer" \/ v.time >= 1
FirstVisit(s) ==
  LET choices == {i \in DOMAIN s.visits : Decisive(s.visits[i])}
  IN IF choices = {} THEN 0 ELSE CHOOSE i \in choices : \A j \in choices : i <= j
ExpectedWinner(s) == LET i == FirstVisit(s) IN
  IF i = 0 THEN "none" ELSE IF s.visits[i].time < 1 THEN "result" ELSE "deadline"
ExpectedCause(s) == IF ExpectedWinner(s) = "deadline" THEN "timeout" ELSE s.outcome

ImmutableElection(s) ==
  \A i \in DOMAIN s.elections : s.elections[i] = s.elections[1]
DeadlineEligibility(s) == s.winner = ExpectedWinner(s)
CausePreserved(s) == s.verdict # "pending" =>
  /\ FirstVisit(s) # 0 /\ s.published # "none"
  /\ s.verdict = ExpectedCause(s)
AuthorizedPublication(s) ==
  /\ s.marker \in {17,99}
  /\ (s.marker = 99 => /\ ExpectedWinner(s) = "result"
                        /\ s.outcome = "success" /\ s.physical
                        /\ s.verdict = "success")
  /\ s.downstream = (s.marker = 99)
  /\ (s.verdict = "success" => s.marker = 99)
SingleTimeoutDispatch(s) ==
  /\ s.dispatches <= 1
  /\ (s.published # "none" => s.published = s.winner)
  /\ (s.published = "deadline" => s.dispatches >= 1 /\ s.publisher \in s.hooksReturned)
EarlyHadRemaining(s) ==
  \E i \in DOMAIN s.visits :
    /\ s.visits[i].source = "timer" /\ s.visits[i].time = 0
    /\ \A j \in 1..i : ~Decisive(s.visits[j])
NeedsInternal(s) ==
  (\E w \in {"body","timer","fallback"} : s.phase[w] \in {"dispatch","notify"})
  \/ s.phase["timer"] = "returned"
  \/ (s.phase["timer"] = "finished" /\ EarlyHadRemaining(s) /\ ~s.rearmed /\ ~s.due)
  \/ (s.physical /\ s.published = "none" /\ s.phase["fallback"] = "idle")
  \/ (s.verdict = "pending" /\
       (s.published = "deadline" \/ (s.published = "result" /\ s.physical)))
=============================================================================
