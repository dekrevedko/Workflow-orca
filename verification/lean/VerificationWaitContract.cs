using System.Reflection;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

// The verification executables compile the providers' DAG rules as linked source.
// Unlike these tools, the providers have friend access to the workflow-only property.
// Read the actual value for the mixed-batch check and fail if the property moves.
internal static class VerificationWaitContract
{
    private static readonly PropertyInfo Mapping = typeof(ProviderCommitBatch)
        .GetProperty("WaitContract", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingMemberException(nameof(ProviderCommitBatch), "WaitContract");

    extension(ProviderCommitBatch batch)
    {
        internal object? WaitContract => Mapping.GetValue(batch);
    }
}
