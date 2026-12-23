using OrcaCore.Providers.SqlServer.Internal.Conversion;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerSchema
{
    // Measured on the frozen 045b4caa installation, including its original migration journal.
    internal const string PredecessorJournal = "ef7eaa4f46504502d892b21d9a4cade29f388cbb19f8c50a4e76791a64cb6e54";
    internal const string PredecessorShape = "acbb3a827a2dfb08719aa838b5d5cd18273a030c5017b7fd19348ac1d67a235b";

    internal static Task VerifyLegacyShapeAsync(OfflineStore store, string schemaName, CancellationToken token) =>
        CheckShapeAsync(store.Connection, store.Transaction, schemaName, PredecessorShape, token);
}
