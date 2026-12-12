using System.Text.Json;

// Optional seeded exploration. Each candidate remains structured while shrinking:
// edges, complete history records, or complete lease actions are removed.
internal static class RandomCompare
{
    private sealed record Sample(string Kind, int[][] Graph, int[][] Steps);

    internal static async Task<int> Run(string[] args, Func<int[][], bool> graphAccepts,
        Func<string, IEnumerable<object>, bool, Task<string>> lean)
    {
        if (args[1] != "--seed" || !int.TryParse(args[2], out var seed) || args[3] != "--cases" ||
            !int.TryParse(args[4], out var count) || count < 1 || count > 100000 ||
            (args.Length == 6 && args[5] != "--negative-control"))
            throw new ArgumentException("Expected --seed <integer> --cases <1..100000> [--negative-control].");
        var negative = args.Length == 6;
        var rng = new Random(seed);
        var samples = new List<Sample>();
        for (var i = 0; i < count; i++)
        {
            var n = rng.Next(1, 7);
            var graph = Enumerable.Range(0, n).Select(_ => Enumerable.Range(0, n)
                .Where(_ => rng.Next(4) == 0).OrderBy(_ => rng.Next()).ToArray()).ToArray();
            if (rng.Next(8) == 0) graph[rng.Next(n)] = [n];
            if (rng.Next(8) == 0) graph[rng.Next(n)] = [0, 0];
            samples.Add(new("graph", graph, []));

            // Valid acyclic graphs with shuffled direct dependency order, plus deliberate
            // invalid mutations; histories include valid prefixes and malformed records.
            if (i % 8 < 4) n = 1; // Complete base cases for every outcome.
            else n = rng.Next(2, 7);
            graph = Enumerable.Range(0, n).Select(node => Enumerable.Range(0, node)
                .Where(_ => rng.Next(2) == 0).OrderBy(_ => rng.Next()).ToArray()).ToArray();
            var template = (i % 4) switch
            {
                0 => new[] { (0, 0), (1, 0), (3, 0), (5, 0) },
                1 => new[] { (0, 0), (2, 0), (5, 0) },
                2 => new[] { (0, 0), (1, 0), (4, 0), (3, 2), (5, 0) },
                _ => new[] { (0, 0), (6, 0), (7, 0), (1, 0), (3, 0), (5, 0) }
            };
            if (n > 1)
            {
                var sequence = new List<(int, int)> { (0, 0) };
                if (i % 4 == 3) { sequence.Add((6, 0)); sequence.Add((7, 0)); }
                var cancel = i % 4 == 2 ? rng.Next(n) : -1;
                for (var node = 0; node < n; node++)
                {
                    sequence.Add((1, node));
                    if (node == cancel) { sequence.Add((4, 0)); sequence.Add((3, node * 3 + 2)); break; }
                    sequence.Add((3, node * 3 + (i % 4 == 1 && node == n - 1 ? 1 : 0)));
                }
                sequence.Add((5, 0));
                template = sequence.ToArray();
            }
            var steps = template
                .Select((x, j) => new[] { 1, j + 1, j + 1, x.Item1, x.Item2 }).ToArray();
            if (i % 8 >= 4 && rng.Next(2) == 0) steps[^1][1] = 99;
            samples.Add(new("history", graph, steps));
            // Request 1 gets the first grant; later actions contend using request 2.
            // A committed first operation guarantees that each replay has a receipt.
            var actions = new List<int[]> { new[] { 0, 1, 0 }, new[] { 3, 1, 0 } };
            var length = rng.Next(3, 12);
            for (var j = 0; j < length; j++)
            {
                var kind = rng.Next(5);
                var owner = kind == 0 ? 2 : rng.Next(1, 5);
                actions.Add([kind, owner, rng.Next(0, 26)]);
            }
            samples.Add(new("lease", [], actions.ToArray()));
        }

        object Input(Sample s) => s.Kind switch
        {
            "graph" => s.Graph,
            "history" => new[] { 4, s.Graph.Length }
                .Concat(s.Graph.SelectMany(row => new[] { row.Length }.Concat(row)))
                .Concat(s.Steps.SelectMany(step => step)).ToArray(),
            _ => new[] { 5 }.Concat(s.Steps.SelectMany(x => x)).ToArray()
        };
        async Task<(bool mismatch, string scope, string production, string model)> Check(Sample s, string? batched = null)
        {
            var graph = s.Kind == "graph";
            var input = Input(s);
            string expected;
            if (graph)
            {
                expected = graphAccepts(s.Graph) ? "true" : "false";
            }
            else if (s.Kind == "history")
            {
                var comparison = SchedulerRecovery.Make(s.Graph, s.Steps);
                expected = JsonSerializer.Serialize(comparison.Item2);
            }
            else
            {
                var trace = s.Steps.SelectMany(x => x).ToArray();
                expected = JsonSerializer.Serialize(FenceCases.Observe(trace));
            }
            var output = batched ?? await lean(args[0], new[] { input }, !graph);
            using var reader = new StringReader(output);
            var actual = reader.ReadLine() ?? throw new InvalidDataException("Missing Lean output.");
            if (reader.ReadLine() is not null) throw new InvalidDataException("Unexpected extra Lean output.");
            string scope;
            bool mismatch;
            if (graph)
            {
                if (actual is not ("true" or "false")) throw new InvalidDataException("Invalid Lean graph output: " + actual);
                if (negative) expected = expected == "true" ? "false" : "true";
                mismatch = actual != expected;
                scope = "graph acceptance";
            }
            else
            {
                var left = JsonSerializer.Deserialize<int[]>(expected) ?? throw new InvalidDataException("Missing production result.");
                var right = JsonSerializer.Deserialize<int[]>(actual) ?? throw new InvalidDataException("Invalid Lean runtime result.");
                mismatch = !left.SequenceEqual(right);
                var index = Enumerable.Range(0, Math.Min(left.Length, right.Length)).FirstOrDefault(i => left[i] != right[i], -1);
                scope = index < 0 ? "length" : s.Kind == "lease"
                    ? $"action {s.Steps[index / 6][0]}, field {index % 6}" : $"field {index}";
            }
            return (mismatch, scope, expected, actual);
        }

        async Task<string[]> Batch(bool graphs)
        {
            var selected = samples.Where(s => (s.Kind == "graph") == graphs).ToArray();
            var output = await lean(args[0], selected.Select(Input), !graphs);
            using var reader = new StringReader(output);
            var lines = selected.Select(_ => reader.ReadLine() ?? throw new InvalidDataException("Missing Lean output.")).ToArray();
            if (reader.ReadLine() is not null) throw new InvalidDataException("Unexpected extra Lean output.");
            return lines;
        }
        var graphLines = await Batch(true);
        var runtimeLines = await Batch(false);
        var graphIndex = 0;
        var runtimeIndex = 0;
        var acceptedHistories = 0;
        foreach (var sample in samples)
        {
            var line = sample.Kind == "graph" ? graphLines[graphIndex++] : runtimeLines[runtimeIndex++];
            (bool mismatch, string scope, string production, string model) first;
            try { first = await Check(sample, line); }
            catch (Exception error)
            {
                throw new InvalidDataException($"Comparison failed at seed {seed}, {JsonSerializer.Serialize(sample)}", error);
            }
            if (sample.Kind == "history" && first.production != "[-1]") acceptedHistories++;
            if (!first.mismatch) continue;
            var minimal = sample;
            var changed = true;
            while (changed)
            {
                changed = false;
                foreach (var candidate in Shrinks(minimal))
                {
                    if (candidate.Kind == "lease")
                    {
                        // Removing a prerequisite may make the production trace adapter
                        // inapplicable; never classify that as a Lean disagreement.
                        try { _ = FenceCases.Observe(candidate.Steps.SelectMany(x => x).ToArray()); }
                        catch (InvalidOperationException ex) when (ex.Message == "Missing replay receipt") { continue; }
                    }
                    var result = await Check(candidate);
                    if (!result.mismatch || result.scope != first.scope) continue;
                    minimal = candidate;
                    changed = true;
                    break;
                }
            }
            var last = await Check(minimal);
            if (!last.mismatch || last.scope != first.scope)
                throw new InvalidDataException("Could not reproduce the minimized discrepancy.");
            if (negative && (minimal.Kind != "graph" || minimal.Graph.Length != 0 || sample.Graph.Length == 0))
                throw new InvalidDataException("Negative control did not shrink a graph to the empty graph.");
            var source = negative ? "inverted-control" : "production";
            var title = negative ? "Expected negative control" : "Disagreement";
            Console.Error.WriteLine($"{title} seed={seed} kind={sample.Kind} scope={first.scope}\n" +
                $"original={JsonSerializer.Serialize(sample)} {source}={first.production} lean={first.model}\n" +
                $"minimized={JsonSerializer.Serialize(minimal)} {source}={last.production} lean={last.model}\n" +
                $"Replay: dotnet run --project \"{Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Compare.csproj"))}\" -c Release -- \"{Path.GetFullPath(args[0])}\" --seed {seed} --cases {count}" + (negative ? " --negative-control" : ""));
            return negative ? 0 : 1;
        }
        if (negative) throw new InvalidDataException("Negative control failed to produce a disagreement.");
        Console.WriteLine($"Seed {seed}: compared {count} graphs, {count} histories " +
            $"({acceptedHistories} accepted, {count - acceptedHistories} rejected), and {count} lease traces.");
        return 0;
    }

    private static IEnumerable<Sample> Shrinks(Sample sample)
    {
        if (sample.Kind == "graph" && sample.Graph.Length > 0 &&
            sample.Graph.Take(sample.Graph.Length - 1).SelectMany(row => row).All(d => d < sample.Graph.Length - 1))
            yield return sample with { Graph = sample.Graph[..^1] };
        for (var i = sample.Kind == "lease" ? 1 : 0; i < sample.Steps.Length; i++)
        {
            var shorter = sample.Steps.Where((_, j) => i != j).ToArray();
            if (sample.Kind == "history")
            {
                // Keep contiguous record versions and retain deliberately corrupt versions.
                shorter = shorter.Select((step, j) =>
                    new[] { step[0], step[1] == 99 ? 99 : j + 1, step[2], step[3], step[4] }).ToArray();
            }
            yield return sample with { Steps = shorter };
        }
        for (var i = 0; i < sample.Graph.Length; i++)
            for (var j = 0; j < sample.Graph[i].Length; j++)
            {
                var graph = sample.Graph.Select(row => row.ToArray()).ToArray();
                graph[i] = graph[i].Where((_, k) => k != j).ToArray();
                yield return sample with { Graph = graph };
            }
    }
}
