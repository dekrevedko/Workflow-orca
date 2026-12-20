using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.InMemory;

internal sealed partial class InMemoryWorkflowProvider : IWorkflowContractCatalog
{
    private readonly Dictionary<string, string> contracts = new(StringComparer.Ordinal);

    Task IWorkflowContractCatalog.InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Guid IWorkflowContractCatalog.Incarnation => incarnation;

    WorkflowCatalogConflict? IWorkflowContractCatalog.Bind(IReadOnlyList<WorkflowCatalogEntry> entries)
    {
        var batch = WorkflowCatalogEntry.Ordered(entries);
        lock (gate)
        {
            var staged = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (entry, index) in batch)
            {
                if (contracts.TryGetValue(entry.Key, out var value) || staged.TryGetValue(entry.Key, out value))
                {
                    if (value != entry.Canonical) return new(index, value);
                }
                else staged.Add(entry.Key, entry.Canonical);
            }

            foreach (var pair in staged) contracts.Add(pair.Key, pair.Value);
            return null;
        }
    }

    string? IWorkflowContractCatalog.Read(string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        lock (gate) return contracts.GetValueOrDefault(key);
    }
}
