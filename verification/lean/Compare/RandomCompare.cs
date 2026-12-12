using System.Text.Json;

// Optional seeded exploration. Each candidate remains structured while shrinking:
// edges, complete history records, or complete lease actions are removed.
internal static class RandomCompare
{
    private const int LeaseFields = 6;

    private sealed record Sample(string Kind, int[][] Graph, int[][] Steps)
    {
        // Identifies the same command across candidate deletions and history renumbering.
        public int[] StepIds { get; init; } = Enumerable.Range(1, Steps.Length).ToArray();
    }

    private static int Difference(int[] left, int[] right) =>
        Enumerable.Range(0, Math.Min(left.Length, right.Length)).FirstOrDefault(i => left[i] != right[i], -1);

    private static string LeaseScope(Sample sample, int index)
    {
        var action = index / LeaseFields;
        return action < sample.Steps.Length
            ? $"step {sample.StepIds[action]}, action {sample.Steps[action][0]}, field {index % LeaseFields}"
            : $"extra output, field {index}";
    }

    private static void CheckRepeatedLeaseAction()
    {
        var sample = new Sample("lease", [], [[0, 1, 0], [2, 1, 1], [2, 1, 1]]);
        var candidates = Shrinks(sample).ToArray();
        var original = FaultScope(sample);
        // The injected observation follows the final release even when that is a different command.
        // Deleting the first release must preserve the failure identity. Deleting the target must lose it.
        if (candidates.Length != 2 || FaultScope(candidates[0]) != original ||
            FaultScope(candidates[1]) == original)
            throw new InvalidDataException("Lease shrink changed the identity of a repeated action.");
        Console.WriteLine("Lease shrink control preserved the original identity among identical actions.");

        static string FaultScope(Sample trace)
        {
            var production = FenceCases.Observe(trace.Steps.SelectMany(step => step).ToArray());
            var fault = production.ToArray();
            fault[^1] ^= 1;
            return LeaseScope(trace, Difference(production, fault));
        }
    }

    internal static async Task<int> Run(string[] args, Func<int[][], bool> graphAccepts,
        Func<string, IEnumerable<object>, bool, Task<string>> lean)
    {
        if (args[1] != "--seed" || !int.TryParse(args[2], out var seed) || args[3] != "--cases" ||
            !int.TryParse(args[4], out var count) || count < 1 || count > 100000 ||
            (args.Length == 6 && args[5] != "--negative-control"))
            throw new ArgumentException("Expected --seed <integer> --cases <1..100000> [--negative-control].");
        var negative = args.Length == 6;
        if (negative) CheckRepeatedLeaseAction();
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
                var index = Difference(left, right);
                if (s.Kind == "lease")
                {
                    var firstField = index < 0 ? Math.Min(left.Length, right.Length) : index;
                    scope = LeaseScope(s, firstField);
                    if (index < 0) scope += " (output length)";
                }
                else if (mismatch && Rejected(left) != Rejected(right))
                {
                    var rejectedBy = Rejected(left) ? "production" : "Lean";
                    var rejectedPrefix = await FirstRejectedPrefix(s, turnToLean: Rejected(right));
                    scope = rejectedPrefix == 0
                        ? $"{rejectedBy} rejected empty prefix"
                        : $"{rejectedBy} first rejected prefix ending at step {s.StepIds[rejectedPrefix - 1]} " +
                          $"(record kind {s.Steps[rejectedPrefix - 1][3]})";
                }
                else
                {
                    scope = index < 0 ? "length" : $"field {index}";
                }
            }
            return (mismatch, scope, expected, actual);
        }

        async Task<(bool mismatch, string scope, string production, string model)> CheckAt(
            Sample sample, string stage, string? batched = null)
        {
            try { return await Check(sample, batched); }
            catch (Exception error)
            {
                throw new InvalidDataException($"{stage} failed at seed {seed}, sample {JsonSerializer.Serialize(sample)}.", error);
            }
        }

        async Task<int> FirstRejectedPrefix(Sample sample, bool turnToLean)
        {
            // The full input already rejected. Probe only proper prefixes, stopping at the first rejection.
            var prefixes = Enumerable.Range(0, sample.Steps.Length)
                .Select(count => sample with { Steps = sample.Steps[..count], StepIds = sample.StepIds[..count] })
                .ToArray();
            if (!turnToLean)
            {
                foreach (var prefix in prefixes)
                    if (Rejected(SchedulerRecovery.Make(prefix.Graph, prefix.Steps).Item2))
                        return prefix.Steps.Length;
            }
            else if (prefixes.Length > 0)
            {
                var lines = await Batch(prefixes, graphs: false);
                for (var i = 0; i < lines.Length; i++)
                {
                    var result = JsonSerializer.Deserialize<int[]>(lines[i]) ??
                        throw new InvalidDataException("Missing Lean history prefix result.");
                    if (Rejected(result)) return i;
                }
            }
            return sample.Steps.Length;
        }

        static bool Rejected(int[] result) => result is [-1];

        async Task<string[]> Batch(Sample[] selected, bool graphs)
        {
            string output;
            try { output = await lean(args[0], selected.Select(Input), !graphs); }
            catch (Exception error)
            {
                var context = $"seed {seed}, {selected.Length} samples, starting with {JsonSerializer.Serialize(selected[0])}";
                throw new InvalidDataException($"Lean batch execution failed at {context}.", error);
            }
            using var reader = new StringReader(output);
            var lines = new string[selected.Length];
            for (var i = 0; i < selected.Length; i++)
                lines[i] = reader.ReadLine() ?? throw new InvalidDataException(
                    $"Missing Lean batch output at seed {seed}, response {i + 1}, sample {JsonSerializer.Serialize(selected[i])}.");
            if (reader.ReadLine() is not null)
                throw new InvalidDataException($"Unexpected extra Lean batch output at seed {seed}, after " +
                    $"{selected.Length} responses, last sample {JsonSerializer.Serialize(selected[^1])}.");
            return lines;
        }
        var graphLines = await Batch(samples.Where(s => s.Kind == "graph").ToArray(), graphs: true);
        var runtimeLines = await Batch(samples.Where(s => s.Kind != "graph").ToArray(), graphs: false);
        var graphIndex = 0;
        var runtimeIndex = 0;
        var acceptedHistories = 0;
        foreach (var sample in samples)
        {
            var line = sample.Kind == "graph" ? graphLines[graphIndex++] : runtimeLines[runtimeIndex++];
            var first = await CheckAt(sample, "Comparison", line);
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
                        catch (Exception error)
                        {
                            throw new InvalidDataException($"Lease shrink failed at seed {seed}, sample " +
                                $"{JsonSerializer.Serialize(candidate)}.", error);
                        }
                    }
                    var result = await CheckAt(candidate, "Shrink comparison");
                    if (!result.mismatch || result.scope != first.scope) continue;
                    minimal = candidate;
                    changed = true;
                    break;
                }
            }
            var last = await CheckAt(minimal, "Minimized replay");
            if (!last.mismatch || last.scope != first.scope)
                throw new InvalidDataException($"Could not reproduce the minimized discrepancy at seed {seed}, " +
                    $"sample {JsonSerializer.Serialize(minimal)}.");
            if (negative && (minimal.Kind != "graph" || minimal.Graph.Length != 0 || sample.Graph.Length == 0))
                throw new InvalidDataException($"Negative control did not shrink a graph to the empty graph at " +
                    $"seed {seed}, sample {JsonSerializer.Serialize(sample)}.");
            var source = negative ? "inverted-control" : "production";
            var title = negative ? "Expected negative control" : "Disagreement";
            Console.Error.WriteLine($"{title} seed={seed} kind={sample.Kind} scope={first.scope}\n" +
                $"original={JsonSerializer.Serialize(sample)} {source}={first.production} lean={first.model}\n" +
                $"minimized={JsonSerializer.Serialize(minimal)} {source}={last.production} lean={last.model}\n" +
                $"Replay from repository root: dotnet run --project verification/lean/Compare -c Release -- \"{Path.GetFullPath(args[0])}\" --seed {seed} --cases {count}" + (negative ? " --negative-control" : ""));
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
            yield return sample with { Steps = shorter, StepIds = sample.StepIds.Where((_, j) => i != j).ToArray() };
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
