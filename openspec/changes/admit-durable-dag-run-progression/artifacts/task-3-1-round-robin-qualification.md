# DAG dispatcher order over three discovery waves

`DagScheduler_VisitsEligibleRunsOncePerWave` exercises the DG-P23 dispatch
witness with three runs, three authored nodes per run and a one-slot limit.
The scheduler uses the real provider discovery page. Its ready outbox is
inactive for the fixture. A separate role-independent host performs all
real child starts, event ingress and joins.

Each measured page returns the three eligible runs in creation order. The
scheduler's first checkpoint visits match that page order while all three
mapper gates remain held. At that cut each run has one evaluation for the
wave and zero later evaluations. After the gates open, every run commits
one admission and holds its slot in a real durable wait. A separate marker
visit fences the dispatcher after the full-version reads. The next-wave
mappers still have zero calls, and each run has one new admission request
identity for that wave. The worker then completes and joins those children
before the following measured pass.

Each final journal contains three authored-order admissions and three
joins. Each child starts once with its committed input. The focused Release
test passed on in-memory, PostgreSQL and SQL Server. The observation is a
finite FIFO witness. It measures dispatcher visits and admission requests,
while mapper thread scheduling and admission completion order vary.
