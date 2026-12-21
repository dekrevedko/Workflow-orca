using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore : IWorkflowContractCatalog
{
    private RelationalWorkflowContractCatalog? catalog;

    private RelationalWorkflowContractCatalog Catalog =>
        LazyInitializer.EnsureInitialized(ref catalog, () => new RelationalWorkflowContractCatalog(
            () => dataSource.CreateConnection(),
            () => InitializeAsync(CancellationToken.None).GetAwaiter().GetResult(),
            "", postgres: true, IncarnationGuard));

    Guid IWorkflowContractCatalog.Incarnation => Catalog.Incarnation;
    WorkflowCatalogConflict? IWorkflowContractCatalog.Bind(IReadOnlyList<WorkflowCatalogEntry> entries) => Catalog.Bind(entries);
    string? IWorkflowContractCatalog.Read(string key) => Catalog.Read(key);
}
