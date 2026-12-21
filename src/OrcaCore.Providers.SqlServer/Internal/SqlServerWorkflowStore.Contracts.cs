using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore : IWorkflowContractCatalog
{
    private RelationalWorkflowContractCatalog? catalog;

    private RelationalWorkflowContractCatalog Catalog =>
        LazyInitializer.EnsureInitialized(ref catalog, () => new RelationalWorkflowContractCatalog(
            () => new Microsoft.Data.SqlClient.SqlConnection(documents.ConnectionString),
            () => documents.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult(),
            SqlServerSchema.QuoteSchema(documents.Schema) + ".", postgres: false, IncarnationGuard));

    Task IWorkflowContractCatalog.InitializeAsync(CancellationToken cancellationToken) => documents.InitializeAsync(cancellationToken);
    Guid IWorkflowContractCatalog.Incarnation => Catalog.Incarnation;
    WorkflowCatalogConflict? IWorkflowContractCatalog.Bind(IReadOnlyList<WorkflowCatalogEntry> entries) => Catalog.Bind(entries);
    string? IWorkflowContractCatalog.Read(string key) => Catalog.Read(key);
}
