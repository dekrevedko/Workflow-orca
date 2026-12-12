using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
if (args is ["controller", var preview, var candidate])
    await new Rehearsal(preview, candidate, deadline.Token).RunAsync();
else
    await Worker.RunAsync(args, deadline.Token);

internal static class Evidence
{
    internal static void Require(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    internal static void Write(string phase, object data) =>
        Console.WriteLine(JsonSerializer.Serialize(new { phase, data }));

    internal static string Env(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing {name}.");

    internal static void VerifyLoadedPackages()
    {
        var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "expected-assemblies.json")))!;
        Require(expected.Count == 9, "Expected the exact nine-package consumer closure.");
        var loaded = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, expectedHash) in expected)
        {
            var assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(name));
            Require(Path.GetDirectoryName(assembly.Location) == AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                $"Loaded {name} outside the installed consumer.");
            var actual = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(assembly.Location)));
            Require(actual == expectedHash, $"Loaded {name} differs from its verified package.");
            loaded.Add(name, actual);
        }
        Write("loaded-packages", new { process = Environment.ProcessId, assemblies = loaded });
    }
}

internal sealed record RunReceipt(string Workflow, string Dag, string[] Children, string WorkflowFingerprint,
    string DagFingerprint, int WorkflowOutput, int DagOutput);
