using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class CatalogImport
{
    private sealed record Import(string[] Rows, int[] Prices, int Rejected);

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var import = Workflow.Ephemeral<Import>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string[]>(rows => new Import(rows, [], 0))
            .ForEach<string, string, int>(s => s.Value.Rows, ForEachOptions.Create(maxItems: 100, maxConcurrency: 3),
                row => row.Item, body => body.Then(context =>
                {
                    if (!int.TryParse(context.State, out var cents) || cents <= 0)
                        throw new FormatException("Price must be positive cents.");
                    return ValueTask.CompletedTask;
                }).Return(s => int.Parse(s.Value)))
            // Keep valid prices in input order and report rejected rows separately.
            .WhenAllOutcomes((s, results) => s.Value with
            {
                Prices = results.OfType<ForEachItemOutcome<int>.Succeeded>().Select(r => r.Result).ToArray(),
                Rejected = results.Count(r => r is ForEachItemOutcome<int>.Failed)
            })
            .End(s => $"prices {string.Join(",", s.Value.Prices)}, {s.Value.Rejected} rejected")
            .Build();
        return await RunLocal(import, ["450", "N/A", "-1", "125"], "catalog-1", token);
    }
}
