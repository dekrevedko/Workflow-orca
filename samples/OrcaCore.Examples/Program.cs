using OrcaCore.Examples;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

if (args is ["--dag"])
    await DagExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args is ["--structured"])
    await StructuredExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args.Length == 0)
    await ExampleRunner.RunAllAsync(shutdown.Token).ConfigureAwait(false);
else
    throw new ArgumentException("Usage: OrcaCore.Examples [--dag|--structured]");
