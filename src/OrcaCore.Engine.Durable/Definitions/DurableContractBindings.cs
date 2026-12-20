using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Compilation;

namespace OrcaCore.Engine.Durable.Definitions;

internal sealed record EventAdapterMapping(WorkflowEventContract Contract, bool Writer, Type? PayloadType);

internal sealed class DurableContractBindings
{
    private readonly ContractMapping[] declarations;
    private readonly EventAdapterMapping[] writers;
    internal WorkflowContractSet Set { get; }

    internal DurableContractBindings(IWorkflowContractCatalog catalog, IEnumerable<EventAdapterMapping> mappings)
    {
        var adapters = mappings.ToArray();
        writers = adapters.Where(m => m.Writer).ToArray();
        declarations = adapters.Select(m =>
        {
            if (m.Contract.BoundPayloadType != m.PayloadType)
                throw new ArgumentException("Use the typed mapping overload for a payload-bearing contract.");
            return new ContractMapping(m.Contract.EventName.Value, m.Contract.Version.Value, m.PayloadType, m.Writer);
        }).ToArray();
        Set = new WorkflowContractSet
        {
            Persist = rows =>
            {
                var result = catalog.Bind(rows.Select(r => new WorkflowCatalogEntry(r.Key, r.Canonical)).ToArray());
                return result is null ? null : (result.Index, result.Existing);
            },
            Read = catalog.Read
        };
    }

    internal bool CanPublish(object definition) =>
        WorkflowContractSet.Manifest(definition).Events.Where(e => e.IsWriter)
            .All(e => declarations.Any(d => d.Writer && d.Name == e.Name && d.Version == e.Version &&
                d.PayloadType == e.PayloadType));

    internal void InstallReaders()
    {
        if (declarations.Any(m => m.Writer))
            throw new NotSupportedException("Callback-only ingress cannot own an event writer.");
        _ = Install([]);
    }

    internal ContractMismatch? Install(IReadOnlyList<WorkflowContractCandidate> batch)
    {
        var failure = Set.Bind(batch, declarations);
        if (failure is { Index: < 0 }) throw new InvalidOperationException(failure.Diagnostic);
        return failure;
    }

    internal WorkflowEventContract ResolveWriter(string name, int version)
    {
        var writer = writers.FirstOrDefault(m =>
            m.Contract.EventName.Value == name && m.Contract.Version.Value == version);
        if (writer is null || !Set.Supports(name, version, writer.PayloadType, true))
            throw new NotSupportedException("The current host has no verified writer for this contract.");
        return writer.Contract;
    }

    internal static string WireDigest(Type? type) => WorkflowWireSchema.Digest(type);

    internal bool CanRead(WorkflowEventContract contract) =>
        Set.Supports(contract.EventName.Value, contract.Version.Value, contract.BoundPayloadType, false);
}
