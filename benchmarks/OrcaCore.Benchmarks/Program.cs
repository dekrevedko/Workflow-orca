using BenchmarkDotNet.Running;
using OrcaCore.Benchmarks.Scenarios;

if (args is ["--smoke"] or ["--smoke-all"])
{
    var execution = new EphemeralExecutionLoopBenchmarks { StepCount = 10 };
    execution.Setup();
    try
    {
        if (await execution.StartAndComplete() != 10)
            throw new InvalidOperationException("Ephemeral benchmark did not execute all steps.");
    }
    finally { execution.Cleanup(); }

    var commits = new ProviderCommitBenchmarks();
    commits.Setup();
    try { await commits.AppendCommitBatch(); }
    finally { commits.Cleanup(); }

    var serialization = new ProviderSerializationMaterializationBenchmarks();
    await serialization.SetupAsync();
    try
    {
        serialization.SerializeAndDeserializePayload();
        serialization.DeserializeExistingPayload();
        if ((await serialization.LoadTailMaterializesEvents()).Count != 128 ||
            (await serialization.LoadCheckpointAndMaterializePayload()).Sequence != 1)
            throw new InvalidOperationException("Provider materialization benchmark returned incorrect data.");
    }
    finally { serialization.Cleanup(); }

    var projections = new ManagementProjectionBenchmarks();
    await projections.SetupAsync();
    try
    {
        if (!(await projections.GetProjectedInstance()).HasValue)
            throw new InvalidOperationException("Projection benchmark did not find its seeded instance.");
        await projections.ListRecoveryCandidates();
    }
    finally { projections.Cleanup(); }

    var scheduling = new ResourcePoolTimerSchedulingBenchmarks();
    await scheduling.SetupAsync();
    try
    {
        if ((await scheduling.AcquireAndReleasePoolTicket()).ReleasedTickets.Count != 1 ||
            (await scheduling.ScheduleAndClaimDueTimer()).Count != 1)
            throw new InvalidOperationException("Resource/timer benchmark did not acquire, release, and claim.");
    }
    finally { scheduling.Cleanup(); }

    foreach (var count in new[] { 2, 8, 32 })
        new StructuredFiberExecutionBenchmarks { BranchCount = count }.CompileStructuredPlan();

    var all = args[0] == "--smoke-all";
    foreach (var count in all ? new[] { 8, 128, 512 } : new[] { 8 })
    foreach (var warm in new[] { false, true })
    {
        var governance = new GovernanceRecoveryBenchmarks { Receipts = count, Warm = warm };
        await governance.SeedAsync();
        try
        {
            await governance.SetupAsync();
            try { await governance.ReadHead(); }
            finally { await governance.CleanupAsync(); }
        }
        finally { await governance.DisposeAsync(); }
    }

    foreach (var early in new[] { false, true })
    {
        var timers = new EphemeralTimerBenchmarks();
        await timers.SetupAsync();
        try { await (early ? timers.EarlyAndRearmed() : timers.OnTime()); }
        finally { await timers.CleanupAsync(); }
    }

    foreach (var count in new[] { 8, 64 })
    {
        var retention = new EphemeralRetentionBenchmarks { Waits = count };
        await retention.SetupAsync();
        try { await retention.CancelAndSettleBatch(); }
        finally { await retention.CleanupAsync(); }
    }

    foreach (var width in all ? new[] { 2, 8, 32 } : new[] { 2 })
    {
        Console.WriteLine($"Checking a DAG with {width} children.");
        var dag = new DagFanoutBenchmarks { Width = width };
        await dag.SetupAsync();
        try { await dag.ExecuteAndJoin(); }
        finally { await dag.CleanupAsync(); }
    }

    Console.WriteLine("All benchmark scenarios passed the smoke check.");
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
