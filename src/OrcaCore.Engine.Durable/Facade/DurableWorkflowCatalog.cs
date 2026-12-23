using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Engine.Durable.Diagnostics;

namespace OrcaCore.Engine.Durable;

internal sealed partial class DurableWorkflowDefinitionRegistry
{
    private IDurableStagedWorkflowDefinition[]? pendingCatalog;

    private WorkflowContractCandidate Candidate(Guid id, int version, string fingerprint, object definition)
    {
        var compiled = WorkflowContractCandidate.Create(id, version, fingerprint, definition);
        return runtime.Contracts?.Effects.Bind(compiled, definition) ?? compiled;
    }

    // A provider can reject a binding. Do not run provider I/O from a service
    // constructor before the host has even acquired its list of services.
    internal void StageCatalog(IEnumerable<IDurableStagedWorkflowDefinition> definitions)
    {
        if (runtime.Contracts is null) InstallStagedBatch(definitions);
        else pendingCatalog = definitions.ToArray();
    }

    internal void EnsureCatalogInstalled()
    {
        lock (catalogGate)
        {
            if (pendingCatalog is not { } batch) return;
            pendingCatalog = null; // Installation calls back through Register.
            try { InstallStagedBatch(batch); }
            catch
            {
                pendingCatalog = batch;
                throw;
            }
        }
    }

    internal void InstallStagedBatch(IEnumerable<IDurableStagedWorkflowDefinition> stagedDefinitions)
    {
        ArgumentNullException.ThrowIfNull(stagedDefinitions);
        var staged = stagedDefinitions.ToArray();
        if (staged.Any(definition => definition is null))
        {
            throw new ArgumentException(
                "The staged workflow batch contains a null definition.",
                nameof(stagedDefinitions));
        }

        lock (catalogGate)
        {
            var candidates = new Dictionary<DefinitionKey, IDurableStagedWorkflowDefinition>();
            foreach (var definition in staged)
            {
                if (ContainsPublish(definition.RuntimeDefinition) && !CanDispatch(definition.RuntimeDefinition))
                {
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.HostCompatibility(
                        new DefinitionHostCompatibilityFailure.MissingWorkflowEventDispatcher());
                }

                var missingPools = MissingDurablePools(definition.RuntimeDefinition);
                if (missingPools.Count > 0)
                {
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.HostCompatibility(
                        new DefinitionHostCompatibilityFailure.MissingDurableResourcePools(missingPools));
                }

                if (ResourceFailure(definition.RuntimeDefinition) is { } resourceFailure)
                    throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.HostCompatibility(resourceFailure);

                var key = new DefinitionKey(definition.DefinitionId, definition.DefinitionVersion);
                if (registrations.TryGetValue(key, out var existing))
                {
                    if (existing.Fingerprint.Equals(definition.DefinitionFingerprint) &&
                        WorkflowContractSet.Same(existing.Manifest, WorkflowContractSet.Manifest(definition.RuntimeDefinition)) &&
                        existing.StateType == definition.RuntimeStateType &&
                        definition.HandleType.IsInstanceOfType(existing.Handle))
                    {
                        continue;
                    }

                    WorkflowContractSet.ReportMismatch(existing.Manifest, definition.RuntimeDefinition);
                    throw StagedRegistrationConflict(definition, existing.Fingerprint);
                }

                if (candidates.TryGetValue(key, out var earlier))
                {
                    if (earlier.DefinitionFingerprint.Equals(definition.DefinitionFingerprint) &&
                        WorkflowContractSet.Same(WorkflowContractSet.Manifest(earlier.RuntimeDefinition),
                            WorkflowContractSet.Manifest(definition.RuntimeDefinition)) &&
                        earlier.RuntimeStateType == definition.RuntimeStateType &&
                        earlier.HandleType == definition.HandleType)
                    {
                        continue;
                    }

                    WorkflowContractSet.ReportMismatch(WorkflowContractSet.Manifest(earlier.RuntimeDefinition),
                        definition.RuntimeDefinition);
                    throw StagedRegistrationConflict(definition, earlier.DefinitionFingerprint);
                }

                candidates.Add(key, definition);
            }

            var batch = candidates.Values.ToArray();
            if (BindContracts(batch.Select(d => Candidate(
                    d.DefinitionId.Value, d.DefinitionVersion.Value, d.DefinitionFingerprint.Value, d.RuntimeDefinition))
                    .ToArray()) is { } conflict)
            {
                System.Diagnostics.Trace.TraceWarning(conflict.Diagnostic);
                throw StagedRegistrationConflict(batch[conflict.Index], new DefinitionFingerprint(conflict.Fingerprint));
            }

            foreach (var definition in batch)
            {
                definition.Install(this);
            }
        }
    }

    private static DefinitionHostCompatibilityFailure.ExecutionResources? ResourceFailure(object definition)
    {
        var issues = ((WorkflowDefinitionRuntimeMetadata)definition).ResourceSteps
            .Select(step => step.Policy.Resource!)
            .Select(binding => new ExecutionResourceIssue(binding.Resource, binding.WorkloadClass,
                ExecutionResourceIssueReason.UnsupportedProvider)).ToArray();
        return issues.Length == 0 ? null : new(issues);
    }

    private IReadOnlyList<ResourcePoolName> MissingDurablePools(object runtimeDefinition) =>
        RequiredDurablePools(runtimeDefinition)
            .Where(pool => !configuredResourcePools.Contains(pool.Value))
            .Distinct()
            .OrderBy(pool => pool.Value, StringComparer.Ordinal)
            .ToArray();

    private static WorkflowDefinitionRegistrationConflictException StagedRegistrationConflict(
        IDurableStagedWorkflowDefinition definition,
        DefinitionFingerprint existingFingerprint)
    {
        OrcaCoreDurableDiagnostics.RecordRegistrationConflict();
        var conflict = global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionRegistrationConflict(
            definition.DefinitionId,
            definition.DefinitionVersion,
            existingFingerprint,
            definition.DefinitionFingerprint);
        return global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RegistrationConflict(
            conflict);
    }
}

internal interface IDurableStagedWorkflowDefinition
{
    DefinitionId DefinitionId { get; }
    DefinitionVersion DefinitionVersion { get; }
    DefinitionFingerprint DefinitionFingerprint { get; }
    Type HandleType { get; }
    Type RuntimeStateType { get; }
    object RuntimeDefinition { get; }
    void Install(DurableWorkflowDefinitionRegistry registry);
}

internal sealed class DurableStagedWorkflowDefinition<TInput> : IDurableStagedWorkflowDefinition
{
    private readonly DurableWorkflowDefinition<TInput> definition;

    internal DurableStagedWorkflowDefinition(DurableWorkflowDefinition<TInput> definition)
    {
        this.definition = definition ?? throw new ArgumentNullException(nameof(definition));
        RuntimeDefinition = global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeDefinition(definition);
    }

    public DefinitionId DefinitionId => definition.DefinitionId;
    public DefinitionVersion DefinitionVersion => definition.DefinitionVersion;
    public DefinitionFingerprint DefinitionFingerprint => definition.DefinitionFingerprint;
    public Type HandleType => typeof(DurableDefinitionHandle<TInput>);
    public Type RuntimeStateType => global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition);
    public object RuntimeDefinition { get; }

    public void Install(DurableWorkflowDefinitionRegistry registry) =>
        _ = registry.Register(definition).GetHandleOrThrow();
}

internal sealed class DurableStagedWorkflowDefinition<TInput, TOutput> : IDurableStagedWorkflowDefinition
{
    private readonly DurableWorkflowDefinition<TInput, TOutput> definition;

    internal DurableStagedWorkflowDefinition(DurableWorkflowDefinition<TInput, TOutput> definition)
    {
        this.definition = definition ?? throw new ArgumentNullException(nameof(definition));
        RuntimeDefinition = global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeDefinition(definition);
    }

    public DefinitionId DefinitionId => definition.DefinitionId;
    public DefinitionVersion DefinitionVersion => definition.DefinitionVersion;
    public DefinitionFingerprint DefinitionFingerprint => definition.DefinitionFingerprint;
    public Type HandleType => typeof(DurableDefinitionHandle<TInput, TOutput>);
    public Type RuntimeStateType => global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.RuntimeStateType(definition);
    public object RuntimeDefinition { get; }

    public void Install(DurableWorkflowDefinitionRegistry registry) =>
        _ = registry.Register(definition).GetHandleOrThrow();
}
