using System.Collections.Concurrent;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting;

namespace OrcaCore.Engine.Durable.Definitions;

/// <summary>
/// Keeps the workflow definition versions a durable host can resume.
/// </summary>
internal sealed partial class DurableDefinitionRegistry
{
    private readonly ConcurrentDictionary<DurableDefinitionKey, RegisteredDefinition> definitions = [];
    internal DurableContractBindings? Contracts { get; init; }
    internal string? Partition { get; init; }

    internal ExecutionResourceCatalog ExecutionResources { get; init; } = ExecutionResourceCatalog.Empty;

    internal OrdinaryPolicy AdmissionPolicy(ExecutionResourceBinding binding)
    {
        if (!ExecutionResources.Profiles.TryGetValue(binding.Resource, out var profile) ||
            profile.Distributed && profile.Custom is not null ||
            binding.WorkloadClass is { } name && !profile.Classes.ContainsKey(name))
            throw new NotSupportedException("Execution requires a matching local or built-in distributed policy.");
        if (!profile.Distributed)
        {
            var names = string.Concat(profile.Classes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => FormattableString.Invariant($"{pair.Key.Length}:{pair.Key}={pair.Value.HasValue};")));
            var custom = profile.Custom is not { } c ? "" :
                FormattableString.Invariant($"{c.Id.Length}:{c.Id}/{c.Version}/{c.Digest.Length}:{c.Digest}");
            var revision = FormattableString.Invariant(
                $"local/v1/{profile.Ceiling.HasValue}/{profile.Rate?.Interval.Ticks}/{profile.Rate?.PerLane}/{names}/{custom}");
            return new(profile.Name.Value, null, null, profile.Rate?.Interval ?? default,
                profile.Rate?.PerLane ?? false, binding.WorkloadClass, null, revision) { Local = true };
        }
        // The provider compares all scalar limits. Pin the entire class map too,
        // including classes other than the current candidate's class.
        var classes = string.Concat(profile.Classes.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => FormattableString.Invariant($"{pair.Key.Length}:{pair.Key}={pair.Value};")));
        return new(profile.Name.Value, profile.Ceiling, profile.Rate?.Count, profile.Rate?.Interval ?? default,
            profile.Rate?.PerLane ?? false, binding.WorkloadClass,
            binding.WorkloadClass is null ? null : profile.Classes[binding.WorkloadClass], "ordinary-v1/" + classes)
        {
            QueueClasses = string.Join(",", profile.Classes.Keys.Order(StringComparer.Ordinal).Cast<string?>()
                .Prepend(null).Select(key => Convert.ToHexString(OrdinaryWait.ClassKey(key))))
        };
    }
    internal string? WorkflowEventDestination { get; init; }
    internal int WorkflowEventFailureLimit { get; init; } = Outbox.DurableWorkflowOutboundEventCodec.DefaultFailureLimit;
    internal global::OrcaCore.Abstractions.Providers.WorkerCapabilities? Capabilities
    {
        get
        {
            EnsureInstalled();
            var snapshot = Contracts?.Snapshot(Partition);
            return snapshot is null || WorkflowEventDestination is null
                ? snapshot
                : snapshot with { Destination = WorkflowEventDestination };
        }
    }
    private volatile Action? installCatalog;
    internal Action? InstallCatalog { init => installCatalog = value; }

    // DAG admission and recovery can read the runtime registry before the host
    // starts or a public handle is requested. The facade serializes installation.
    // Keep the callback on failure so a lookup cannot see an unbound catalog.
    private ConcurrentDictionary<DurableDefinitionKey, RegisteredDefinition> InstalledDefinitions
    {
        get
        {
            if (installCatalog is { } install)
            {
                install();
                installCatalog = null;
            }

            return definitions;
        }
    }

    private readonly IServiceProvider? serviceProvider;
    private readonly int maxConcurrentExecutionPathsPerInstance = int.MaxValue;
    private readonly DurableStepThrottleCoordinator stepThrottles = new();

    public DurableDefinitionRegistry()
    {
    }

    public DurableDefinitionRegistry(IServiceProvider serviceProvider)
    {
        ArgumentNullException.ThrowIfNull(serviceProvider);
        this.serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Creates a registry using the common structured-execution host profile.
    /// </summary>
    public DurableDefinitionRegistry(
        StructuredExecutionHostOptions options,
        IServiceProvider? serviceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.MaxConcurrentExecutionPathsPerInstance <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MaxConcurrentExecutionPathsPerInstance,
                "The execution-path limit must be positive.");
        }

        ArgumentNullException.ThrowIfNull(options.StepThrottles);
        var copied = new Dictionary<Type, int>();
        foreach (var throttle in options.StepThrottles)
        {
            ArgumentNullException.ThrowIfNull(throttle);
            if (!copied.TryAdd(throttle.StepType, throttle.MaxConcurrency))
            {
                throw new ArgumentException(
                    $"StepThrottles contains duplicate exact step type '{throttle.StepType.FullName}'.",
                    nameof(options));
            }
        }

        maxConcurrentExecutionPathsPerInstance = options.MaxConcurrentExecutionPathsPerInstance;
        stepThrottles = new DurableStepThrottleCoordinator(copied);
        this.serviceProvider = serviceProvider;
    }

    internal DurableDefinitionRegistry(
        int maxConcurrentExecutionPathsPerInstance,
        IServiceProvider? serviceProvider = null,
        IReadOnlyDictionary<Type, int>? exactStepThrottles = null)
    {
        if (maxConcurrentExecutionPathsPerInstance <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxConcurrentExecutionPathsPerInstance),
                maxConcurrentExecutionPathsPerInstance,
                "MaxConcurrentExecutionPathsPerInstance must be positive.");
        }

        this.maxConcurrentExecutionPathsPerInstance = maxConcurrentExecutionPathsPerInstance;
        stepThrottles = new DurableStepThrottleCoordinator(exactStepThrottles);
        this.serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Registers one immutable workflow definition version.
    /// </summary>
    public void Register<TState>(WorkflowDefinition<TState> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var key = new DurableDefinitionKey(definition.DefinitionId, definition.DefinitionVersion);
        var plan = definition.CompiledPlan;
        foreach (var step in definition.ResourceSteps)
        {
            if (stepThrottles.IsConfigured(step.StepType))
                throw new NotSupportedException("An execution resource cannot also use a legacy step throttle.");
            _ = AdmissionPolicy(step.Policy.Resource!);
        }
        string? policy = null;
        if (Contracts is { } contracts)
        {
            var candidate = Candidate(new WorkflowContractCandidate(key.DefinitionId.Value,
                key.DefinitionVersion.Value, plan.Fingerprint, plan.Contracts), definition);
            policy = candidate.ProtectedPolicyDigest;
            if (!contracts.Set.Contains(candidate) && contracts.Set.Bind([candidate]) is { } conflict)
                throw new InvalidOperationException(conflict.Diagnostic);
        }
        var initializers = plan.Instructions.Where(instruction => instruction.Kind == CompiledInstructionKind.Init).Take(2).ToArray();
        var endings = plan.Instructions.Where(instruction => instruction.Kind == CompiledInstructionKind.End).Take(2).ToArray();
        var fingerprint = plan.Fingerprint;
        // DAG eligibility must not change registration/defense semantics for other
        // workflows (including adversarial runtime-shape certification fixtures).
        var dagBinding = initializers is [{ InputType: { } inputType }] && endings.Length == 1
            ? new DurableDagDefinitionBinding(fingerprint, inputType, endings[0].OutputType,
                endings[0].OutputSchemaIdentity, plan.Contracts.Digest) { ProtectedPolicyDigest = policy }
            : null;
        var registered = new RegisteredDefinition(
            definition,
            plan,
            typeof(TState),
            fingerprint,
            dagBinding,
            policy,
            initializers is [var init] ? init.InputType : null,
            DurableDriverCatalog.CreateExecutor(
                definition,
                serviceProvider,
                maxConcurrentExecutionPathsPerInstance,
                stepThrottles));
        definitions.AddOrUpdate(
            key,
            registered,
            (_, existing) => SameRegistration(existing, registered)
                ? existing
                : throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                    $"Workflow definition '{key.DefinitionId}' version '{key.DefinitionVersion}' " +
                    $"is already registered with state type '{existing.StateType.FullName}' and " +
                    $"fingerprint '{existing.Fingerprint}'. Candidate fingerprint: '{registered.Fingerprint}'."));
    }

    /// <summary>
    /// Resolves the definition version recorded on a durable instance snapshot.
    /// </summary>
    public WorkflowDefinition<TState> ResolveBound<TState>(WorkflowInstanceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return Resolve<TState>(snapshot.DefinitionId, snapshot.DefinitionVersion);
    }

    /// <summary>
    /// Resolves a registered workflow definition version.
    /// </summary>
    public WorkflowDefinition<TState> Resolve<TState>(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion)
    {
        ArgumentNullException.ThrowIfNull(definitionId);
        ArgumentNullException.ThrowIfNull(definitionVersion);

        var key = new DurableDefinitionKey(definitionId, definitionVersion);
        if (!TryVerified(key, out var registered))
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Workflow definition '{definitionId}' version '{definitionVersion}' is not registered.");
        }

        if (registered.Definition is WorkflowDefinition<TState> typed)
        {
            return typed;
        }

        throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
            $"Workflow definition '{definitionId}' version '{definitionVersion}' is registered for " +
            $"state type '{registered.StateType.FullName}', not '{typeof(TState).FullName}'.");
    }

    /// <summary>
    /// Lists the registered definition versions.
    /// </summary>
    public IReadOnlyList<DurableRegisteredDefinition> List()
    {
        return InstalledDefinitions
            .Select(entry => new DurableRegisteredDefinition(
                entry.Key.DefinitionId,
                entry.Key.DefinitionVersion,
                entry.Value.StateType))
            .OrderBy(definition => definition.DefinitionId.Value)
            .ThenBy(definition => definition.DefinitionVersion.Value)
            .ToArray();
    }

    internal IDurableDriverExecutor? ResolveExecutor(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        string? planFingerprint = null,
        string? contractDigest = null)
    {
        return TryVerified(
            new DurableDefinitionKey(definitionId, definitionVersion),
            out var registered) &&
            (contractDigest is null || contractDigest == WorkflowContractSet.Manifest(registered.Definition).Digest) &&
            (planFingerprint is null || string.Equals(
                registered.Fingerprint,
                planFingerprint,
                StringComparison.Ordinal))
            ? registered.Executor
            : null;
    }

    private bool TryVerified(DurableDefinitionKey key,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RegisteredDefinition? registered)
    {
        if (!InstalledDefinitions.TryGetValue(key, out registered)) return false;
        Contracts?.Set.Verify(key.DefinitionId.Value, key.DefinitionVersion.Value);
        return true;
    }

    internal void EnsureInstalled() => _ = InstalledDefinitions;

    internal CompiledWorkflowPlan? ResolvePlan(DefinitionId id, DefinitionVersion version) =>
        TryVerified(new(id, version), out var definition) ? definition.Plan : null;

    internal DurableDagDefinitionBinding? ResolveDagBinding(DefinitionId id, DefinitionVersion version) =>
        TryVerified(new(id, version), out var definition)
            ? definition.DagBinding
            : null;

    internal DurableRegisteredDefinitionBinding? ResolveBinding(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion)
    {
        return TryVerified(
            new DurableDefinitionKey(definitionId, definitionVersion),
            out var registered)
            ? new DurableRegisteredDefinitionBinding(
                definitionId,
                definitionVersion,
                registered.Fingerprint)
            {
                InputType = registered.InputType,
                ProtectedPolicyDigest = registered.ProtectedPolicyDigest,
                ContractDigest = WorkflowContractSet.Manifest(registered.Definition).Digest
            }
            : null;
    }

    internal IReadOnlyList<StepThrottleDebugSnapshot> StepThrottleSnapshots =>
        stepThrottles.Snapshot();

    private static bool SameRegistration(
        RegisteredDefinition existing,
        RegisteredDefinition candidate)
    {
        return existing.StateType == candidate.StateType &&
            WorkflowContractSet.Same(WorkflowContractSet.Manifest(existing.Definition),
                WorkflowContractSet.Manifest(candidate.Definition)) &&
            string.Equals(existing.Fingerprint, candidate.Fingerprint, StringComparison.Ordinal);
    }

    private sealed record RegisteredDefinition(
        object Definition,
        CompiledWorkflowPlan Plan,
        Type StateType,
        string Fingerprint,
        DurableDagDefinitionBinding? DagBinding,
        string? ProtectedPolicyDigest,
        Type? InputType,
        IDurableDriverExecutor Executor);
}

/// <summary>
/// Identifies a durable workflow definition version.
/// </summary>
internal readonly record struct DurableDefinitionKey(
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion);

/// <summary>
/// Describes one registered durable workflow definition version.
/// </summary>
internal sealed record DurableRegisteredDefinition(
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    Type StateType);

internal sealed record DurableRegisteredDefinitionBinding(
    DefinitionId DefinitionId,
    DefinitionVersion DefinitionVersion,
    string Fingerprint)
{
    internal Type? InputType { get; init; }
    internal string? ProtectedPolicyDigest { get; init; }
    internal string? ContractDigest { get; init; }
}

internal sealed record DurableDagDefinitionBinding(string Fingerprint, Type InputType, Type? OutputType,
    string? OutputSchemaIdentity, string ContractDigest)
{
    internal string? ProtectedPolicyDigest { get; init; }
    internal string ChildFingerprint { get; } = DefinitionFingerprint.ForDagChild(Fingerprint, ContractDigest).Value;
}
