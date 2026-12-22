using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace OrcaCore.Verification;

// Ask MSBuild for actual Compile items. Files may be outside the project tree,
// linked into several assemblies or present only in the DAG maintenance build.
internal static class TestSourceOwnership
{
    internal sealed record Membership(string Source, string Project, bool Maintenance, string Symbols = "");

    private static readonly ConcurrentDictionary<string, Lazy<Membership[]>> Snapshots = new(StringComparer.Ordinal);

    internal static IReadOnlyList<Membership> Evaluate(string repoRoot) =>
        Snapshots.GetOrAdd(repoRoot, root => new Lazy<Membership[]>(() => Collect(root))).Value;

    private static Membership[] Collect(string root)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "msbuild", "scripts/verification/TestSourceOwnership.targets", "-nologo", "-getTargetResult:Collect" }
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to evaluate test projects.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("MSBuild test project evaluation did not finish.");
        }
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"MSBuild test project evaluation failed. {error.GetAwaiter().GetResult()} {output.GetAwaiter().GetResult()}");

        using var document = JsonDocument.Parse(output.GetAwaiter().GetResult());
        var items = document.RootElement.GetProperty("TargetResults").GetProperty("Collect").GetProperty("Items");
        var memberships = new HashSet<Membership>();
        foreach (var item in items.EnumerateArray())
        {
            var source = Relative(item, "FullPath");
            if (!source.StartsWith("tests/", StringComparison.Ordinal) ||
                !source.EndsWith(".cs", StringComparison.Ordinal) ||
                source.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                source.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                continue;

            var project = Relative(item, "MSBuildSourceProjectFile");
            var maintenance = bool.Parse(item.GetProperty("Maintenance").GetString()!);
            if (!File.Exists(Path.Combine(root, source)))
                throw new InvalidDataException($"Missing Compile item {source} in {project}.");
            if (!memberships.Add(new Membership(source, project, maintenance, item.GetProperty("Symbols").GetString()!)))
                throw new InvalidDataException($"Duplicate Compile item {source} in {project} with DagMaintenance={maintenance}.");
        }

        if (!memberships.Any(item => !item.Maintenance) || !memberships.Any(item => item.Maintenance))
            throw new InvalidDataException("Missing Release or DAG maintenance test sources.");
        return memberships.OrderBy(item => item.Source, StringComparer.Ordinal)
            .ThenBy(item => item.Project, StringComparer.Ordinal)
            .ThenBy(item => item.Maintenance)
            .ToArray();

        string Relative(JsonElement item, string key) =>
            Path.GetRelativePath(root, item.GetProperty(key).GetString()!).Replace('\\', '/');
    }
}
