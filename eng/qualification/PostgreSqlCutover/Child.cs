using System.Diagnostics;
using System.Text.Json;
using static Evidence;

internal sealed class Child : IAsyncDisposable
{
    private readonly Process process;
    private readonly Task<string> stderr;
    private readonly Dictionary<string, JsonElement> receipts = new(StringComparer.Ordinal);

    internal Child(string executable, string connection, string schema, string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false
        };
        start.Environment.Remove("ORCA_P06_ADMIN");
        start.Environment.Remove("ORCA_P06_CONTAINER");
        start.Environment.Remove("POSTGRES_PASSWORD");
        start.Environment["ORCA_P06_CONNECTION"] = connection;
        start.Environment["ORCA_P06_SCHEMA"] = schema;
        start.ArgumentList.Add(executable);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the installed consumer.");
        stderr = process.StandardError.ReadToEndAsync();
    }

    internal Task SendAsync(string command) => process.StandardInput.WriteLineAsync(command);

    internal async Task<JsonElement> ExpectAsync(string phase, CancellationToken token)
    {
        while (await process.StandardOutput.ReadLineAsync(token) is { } line)
        {
            Track(line);
            if (receipts.TryGetValue(phase, out var receipt)) return receipt;
        }
        await CheckExitAsync(token);
        throw new InvalidOperationException($"Installed consumer exited without the {phase} receipt.");
    }

    internal async Task<IReadOnlyDictionary<string, JsonElement>> JoinAsync(CancellationToken token)
    {
        while (await process.StandardOutput.ReadLineAsync(token) is { } line) Track(line);
        await CheckExitAsync(token);
        return receipts;
    }

    private async Task CheckExitAsync(CancellationToken token)
    {
        await process.WaitForExitAsync(token);
        var diagnostic = await stderr.WaitAsync(token);
        Require(process.ExitCode == 0, $"Installed consumer exited {process.ExitCode}. {diagnostic}");
        Require(receipts.ContainsKey("loaded-packages"), "Installed consumer emitted no package identity evidence.");
    }

    private void Track(string line)
    {
        Console.WriteLine(line);
        using var document = JsonDocument.Parse(line);
        var phase = document.RootElement.GetProperty("phase").GetString()!;
        Require(receipts.TryAdd(phase, document.RootElement.GetProperty("data").Clone()), $"Duplicate worker receipt {phase}.");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(deadline.Token);
            }
        }
        finally
        {
            process.Dispose();
        }
    }
}
