using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;

namespace OrcaCore.Core.Definitions;

/// <summary>
/// Immutable handle for one compiled workflow definition version.
/// </summary>
internal abstract record WorkflowDefinitionRuntimeMetadata : ICompiledContractSource
{
    object ICompiledContractSource.ContractProof => Contracts;
    string ICompiledContractSource.ContractDigest => Contracts.Digest;
    internal abstract TResult Visit<TResult>(IWorkflowDefinitionVisitor<TResult> visitor);
    internal abstract IReadOnlyList<ResourcePoolName> RequiredDurablePools { get; }

    internal abstract IEnumerable<CompiledInstruction> ResourceSteps { get; }
    internal abstract bool ContainsPublish { get; }
    internal abstract WorkflowContractManifest Contracts { get; }
}

internal sealed record WorkflowDefinition<TState> : WorkflowDefinitionRuntimeMetadata
{
    internal override TResult Visit<TResult>(IWorkflowDefinitionVisitor<TResult> visitor) => visitor.Visit(this);
    internal WorkflowDefinition(
        DefinitionId definitionId,
        DefinitionVersion definitionVersion,
        CompiledWorkflowPlan compiledPlan,
        WorkflowPolicySet? policies = null)
    {
        ArgumentNullException.ThrowIfNull(definitionId);
        ArgumentNullException.ThrowIfNull(definitionVersion);
        ArgumentNullException.ThrowIfNull(compiledPlan);

        DefinitionId = definitionId;
        DefinitionVersion = definitionVersion;
        Policies = policies ?? WorkflowPolicySet.Empty;
        CompiledPlan = compiledPlan;
    }

    /// <summary>
    /// Gets the stable workflow definition identity.
    /// </summary>
    public DefinitionId DefinitionId { get; }

    /// <summary>
    /// Gets the immutable version represented by this definition.
    /// </summary>
    public DefinitionVersion DefinitionVersion { get; }

    /// <summary>
    /// Gets the immutable compiler output bound to this definition.
    /// </summary>
    internal CompiledWorkflowPlan CompiledPlan { get; }
    internal override WorkflowContractManifest Contracts => CompiledPlan.Contracts;

    internal override IReadOnlyList<ResourcePoolName> RequiredDurablePools =>
        CompiledPlan.Instructions
            .Where(instruction => instruction.StaticLeaseRequest is not null)
            .SelectMany(instruction => instruction.StaticLeaseRequest!.Requirements)
            .Select(requirement => requirement.Pool)
            .ToArray();

    internal override IEnumerable<CompiledInstruction> ResourceSteps =>
        CompiledPlan.Instructions.Where(step => step.Policy.Resource is not null);

    internal override bool ContainsPublish =>
        CompiledPlan.Instructions.Any(instruction => instruction.Kind == CompiledInstructionKind.Publish);

    public WorkflowPolicySet Policies { get; }
}

internal interface IWorkflowDefinitionVisitor<out TResult>
{
    TResult Visit<TState>(WorkflowDefinition<TState> definition);
}

/// <summary>
/// Cross-assembly runtime access for the implementation-only compiled definition payload.
/// </summary>
internal static class WorkflowDefinitionRuntime
{
    public static object GetPlan<TState>(WorkflowDefinition<TState> definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        return definition.CompiledPlan;
    }
}
