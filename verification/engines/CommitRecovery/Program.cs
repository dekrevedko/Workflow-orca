using CommitRecovery;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using System.Diagnostics;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(12));
var token = deadline.Token;
if (args is ["--claim"])
{
    await Takeover.ChildAsync(token);
    return 1;
}
if (args is ["--child"])
{
    await Crash.ChildAsync(token);
    return 1;
}
var focus = args is [_, _, "--delivery" or "--takeover"] ? args[2] : null;
if (focus != null) args = args[..2];
if (args is not [_, "memory" or "postgres" or "sqlserver"])
    throw new ArgumentException("Expected <Lean executable> memory|postgres|sqlserver");

using var lean = Process.Start(new ProcessStartInfo(Path.GetFullPath(args[0]), "--runtime")
{
    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
})!;
try
{
    var evidence = new Evidence(lean, token);
    if (args[1] == "memory")
    {
        if (focus != "--delivery")
        {
            // The lease schedule controls provider time only on its own store.
            await using var claims = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            await Takeover.RunAsync(claims, claims, token);
        }
        await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var store = storage.GetRequiredService<IWorkflowEventStore>();
        if (focus != "--takeover")
        foreach (bool committed in new[] { false, true })
        {
            var delivery = new Delivery(Guid.NewGuid());
            await delivery.PrepareAsync(storage, evidence, token);
            if (committed) await delivery.CommitAsync(storage, token);
            await delivery.RecoverAsync(storage, evidence, committed, token);
        }
        if (focus == null) await Race.AllAsync(store, store, evidence, token);
    }
    else await Database.RunAsync(args[1], evidence, token, focus);
}
finally
{
    lean.StandardInput.Close();
    if (token.IsCancellationRequested && !lean.HasExited) lean.Kill();
    await lean.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
}
return lean.ExitCode;
