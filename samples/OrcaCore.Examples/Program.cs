using OrcaCore.Examples.PostgreSql;
using OrcaCore.Examples;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("""
        OrcaCore examples

        Start here      --real-world customs        Release freight after clearance
                        --real-world checkout       Calculate an order total
                        --real-world fulfillment    Join inventory and payment decisions

        Explore         --list                      List in-process business workflows
                        --real-world [name]         Run one workflow or the full catalogue
                        --postgres [batch]          List jobs or run a job on a disposable database
                        --protected-bank            Verify rollback evidence across three PostgreSQL workers

        Basics          no arguments                Run a typed workflow
                        --structured                Run branches and batches
                        --dag                       Connect two workflows
                        --terminal                  Observe completion and cancellation without output
        """);
}
else if (args is ["--postgres"])
    Console.WriteLine(string.Join(Environment.NewLine, SqlJob.All.Select(job => job.Batch)));
else if (args is ["--postgres", _] or ["--protected-bank"])
{
    var job = args.Length == 2 ? SqlJob.All.SingleOrDefault(job => job.Batch == args[1]) : null;
    if (args.Length == 2 && job is null)
    {
        Console.Error.WriteLine($"Unknown batch '{args[1]}'. Run --postgres to list the available jobs.");
        Environment.ExitCode = 2;
        return;
    }
    var database = Environment.GetEnvironmentVariable("ORCACORE_SAMPLE_POSTGRES");
    if (string.IsNullOrWhiteSpace(database))
    {
        Console.Error.WriteLine("Set ORCACORE_SAMPLE_POSTGRES to a disposable PostgreSQL database. See samples/OrcaCore.Examples/README.md.");
        Environment.ExitCode = 2;
        return;
    }
    if (job is null)
    {
        shutdown.CancelAfter(TimeSpan.FromMinutes(3));
        Console.WriteLine(await ProtectedBank.RunAsync(database, shutdown.Token));
    }
    else Console.WriteLine(await RunJob.RunAsync(job, database, shutdown.Token));
}
else if (args is ["--list"])
    Console.WriteLine(string.Join(Environment.NewLine, RealWorldExamples.Names));
else if (args is ["--real-world"] or ["--real-world", _])
{
    var names = args.Length == 2 ? new[] { args[1] } : RealWorldExamples.Names;
    foreach (var name in names)
        Console.WriteLine($"{name} => {await RealWorldExamples.RunAsync(name, shutdown.Token)}");
}
else if (args is ["--terminal"])
    Console.WriteLine(await TerminalExample.RunAsync(shutdown.Token));
else if (args is ["--dag"])
    await DagExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args is ["--structured"])
    await StructuredExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args.Length == 0)
    await ExampleRunner.RunAllAsync(shutdown.Token).ConfigureAwait(false);
else
    throw new ArgumentException("Usage: OrcaCore.Examples [--terminal|--dag|--structured|--list|--postgres [batch]|--protected-bank|--real-world [name]]");
