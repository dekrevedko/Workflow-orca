using BenchmarkDotNet.Running;
using OrcaCore.PostgreSql.Benchmarks;

if (args is ["--smoke"])
{
    var inbox = new InboxContentionBenchmarks();
    try
    {
        await inbox.StartAsync();
        foreach (var writers in new[] { 1, 2, 8 })
        {
            inbox.Writers = writers;
            inbox.Accept();
            await inbox.ApplyConcurrently();
            inbox.Verify();
        }
    }
    finally { await inbox.StopAsync(); }
    Console.WriteLine("PostgreSQL inbox contention smoke checks passed.");
    return;
}

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
