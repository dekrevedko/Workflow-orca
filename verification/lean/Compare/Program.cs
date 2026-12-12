using System.Diagnostics;
using System.Text.Json;
using OrcaCore.Abstractions.Durable.Dag;

var host = args.Length == 3 && args[1] is "--host" or "--replay-trace";
if (!host && args.Length is not (1 or 5 or 6))
{
    Console.Error.WriteLine("Usage: dotnet run --project verification/lean/Compare -- <Lean CLI executable> [--seed N --cases N [--negative-control] | --host output-directory | --replay-trace file]");
    return 2;
}

try
{
    if (host) return await HostTrace.RunAsync(args, Run);
    if (args.Length > 1)
        return await RandomCompare.Run(args, ProductionAccepts, Run);
    var cases = Cases().ToArray();
    var stdout = await Run(args[0], cases, false);
    var accepted = 0;
    using var reader = new StringReader(stdout);
    for (var i = 0; i < cases.Length; i++)
    {
        var line = reader.ReadLine();
        if (line is not ("true" or "false"))
            throw new InvalidDataException($"Invalid or missing Lean output at case {i}: {line ?? "<EOF>"}");
        var expected = ProductionAccepts(cases[i]);
        if (expected) accepted++;
        if ((line == "true") != expected)
            throw new InvalidDataException($"Mismatch at case {i}: graph={JsonSerializer.Serialize(cases[i])}; production={expected.ToString().ToLowerInvariant()}; Lean={line}");
    }
    if (reader.ReadLine() is { } extra)
        throw new InvalidDataException($"Unexpected extra Lean output: {extra}");
    Console.WriteLine($"Compared {cases.Length} graphs successfully ({accepted} accepted, {cases.Length - accepted} rejected).");
    var runtime = SchedulerRecovery.Cases()
        .DistinctBy(c => JsonSerializer.Serialize(c.Input))
        .Concat(JoinCases.Cases()).Concat(FenceCases.Cases()).ToArray();
    // Keep each phase non-vacuous if a fixture generator changes.
    foreach (var (phase, count) in new[] { (2, 54), (3, 290), (4, 544), (5, 131) })
        if (runtime.Count(c => c.Input[0] == phase) != count)
            throw new InvalidDataException($"Unexpected corpus size for phase {phase}.");
    var results = await Run(args[0], runtime.Select(c => c.Input), true);
    using var lines = new StringReader(results);
    foreach (var (input, expected) in runtime)
    {
        var line = lines.ReadLine() ?? throw new InvalidDataException("Missing runtime result");
        var actual = JsonSerializer.Deserialize<int[]>(line);
        if (actual is null || !actual.SequenceEqual(expected))
            throw new InvalidDataException($"Runtime mismatch for {JsonSerializer.Serialize(input)}. " +
                $"C# expected {JsonSerializer.Serialize(expected)}, Lean returned {line}.");
    }
    if (lines.ReadLine() is not null) throw new InvalidDataException("Unexpected runtime output");
    foreach (var group in runtime.GroupBy(c => c.Input[0]).OrderBy(g => g.Key))
        Console.WriteLine($"Phase {group.Key} matched on {group.Count()} cases.");
    var histories = runtime.Where(c => c.Input[0] == 4).ToArray();
    var rejected = histories.Count(c => c.Expected is [-1]);
    if (rejected == 0 || rejected == histories.Length)
        throw new InvalidDataException("Recovery needs both valid and invalid histories.");
    Console.WriteLine($"Recovery included {histories.Length - rejected} accepted and {rejected} rejected histories.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex);
    return 1;
}

static bool ProductionAccepts(int[][] graph)
{
    var binding = new DagRunBindingV1(DefinitionId.Parse("01900000-0000-7000-8000-00000000000b"),
        DefinitionVersion.Initial, new string('A', 64));
    var nodes = graph.Select((dependencies, ordinal) =>
        new DagRunNodeV1(ordinal, $"node-{ordinal}", binding, "input", null, dependencies)).ToArray();
    try
    {
        _ = new DagRunGraphV1(binding, "input", nodes);
        return true;
    }
    catch (InvalidDataException)
    {
        return false;
    }
}

static IEnumerable<int[][]> Cases()
{
    // Every adjacency matrix, including diagonal entries, for each size 0 through 4.
    for (var n = 0; n <= 4; n++)
    {
        for (var mask = 0; mask < (1 << (n * n)); mask++)
        {
            var graph = new int[n][];
            for (var node = 0; node < n; node++)
                graph[node] = Enumerable.Range(0, n)
                    .Where(dependency => (mask & (1 << (node * n + dependency))) != 0).ToArray();
            yield return graph;
        }
    }

    // Longer chains, disconnected components, reversed dependency order, cycles,
    // duplicates and out-of-range ordinals exercise cases beyond simple matrices.
    yield return [[], [0], [1], [2], [3]];
    yield return [[4], [0], [1], [2], []];
    yield return [[], [], [1, 0], [2], [1, 3]];
    yield return [[], [0], [], [2], []];
    yield return [[1], [2], [3], [4], [0]];
    yield return [[], [0], [3], [2], [1]];
    yield return [[], [0, 0], [], [], []];
    yield return [[], [5], [], [], []];
    yield return [[], [], [], [], [4]];
}

static async Task<string> Run(string executable, IEnumerable<object> inputs, bool runtime)
{
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true
    };
    if (runtime) start.ArgumentList.Add("--runtime");
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Lean CLI.");
    var stderrTask = process.StandardError.ReadToEndAsync();
    // Read concurrently with writes so a CLI that produces unexpected output cannot block on a full pipe.
    var stdoutTask = process.StandardOutput.ReadToEndAsync();
    try
    {
        using var input = process.StandardInput;
        foreach (var graph in inputs)
            await input.WriteLineAsync(JsonSerializer.Serialize(graph));
    }
    catch (IOException ex)
    {
        // An early exit can break the pipe before the parent sees the diagnostic.
        await process.WaitForExitAsync();
        throw new IOException($"Failed writing to Lean CLI (exit {process.ExitCode}): {await stderrTask} {ex.Message}", ex);
    }
    await process.WaitForExitAsync();
    var stdout = await stdoutTask;
    var stderr = await stderrTask;
    if (process.ExitCode != 0)
        throw new InvalidOperationException($"Lean CLI exited {process.ExitCode}: {stderr}");

    return stdout;
}
