# Task 9.1 in-memory durable startup diagnostic

AC-317 and DU-001 require a startup diagnostic for the development/test
in-memory provider outside explicit development or test use. The full
durable engine emits warning 1902 during the existing workflow-catalog startup
service. The message identifies the selected role and states that restart
durability is unsupported. Generic Hosts use their resolved environment.
Without an environment the startup service takes the warning path through the
configured logger. Development, Test and Testing explicitly select
development or test use.

The compiled `DevelopmentOnlyDurableProviderAcceptanceTests` theory starts
the actual hosted services. Its cases cover Production, Staging, no environment,
three explicitly selected development/test environments, and a false
`IsDevelopmentOnly` role control. The initial production, staging and
missing-environment controls failed against `a9f0a25e` because no warning was
logged. The sample README states exactly what a process exit loses and shows
the command with an explicit Development environment.

This resolves the AC-317 diagnostic and sample-claim slice. The remainder
of task 9.1 tracks the expanded executable authoring journey.
