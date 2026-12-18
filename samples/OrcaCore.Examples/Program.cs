using OrcaCore.Examples;

using var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    shutdown.Cancel();
};

if (args is ["--list"])
    Console.WriteLine(string.Join(Environment.NewLine, RealWorldExamples.Names));
else if (args is ["--real-world"] or ["--real-world", _])
{
    var names = args.Length == 2 ? new[] { args[1] } : RealWorldExamples.Names;
    foreach (var name in names)
        Console.WriteLine($"{name} => {await RealWorldExamples.RunAsync(name, shutdown.Token)}");
}
else if (args is ["--dag"])
    await DagExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args is ["--structured"])
    await StructuredExample.RunAsync(shutdown.Token).ConfigureAwait(false);
else if (args.Length == 0)
    await ExampleRunner.RunAllAsync(shutdown.Token).ConfigureAwait(false);
else
    throw new ArgumentException("Usage: OrcaCore.Examples [--dag|--structured|--list|--real-world [name]]");
