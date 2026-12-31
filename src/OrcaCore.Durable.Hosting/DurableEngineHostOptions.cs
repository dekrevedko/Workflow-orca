using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Outbox;

namespace OrcaCore.Hosting;

/// <summary>
/// Configures one durable workflow-engine host.
/// </summary>
/// <remarks>
/// Pass typed values to AddOrcaCoreDurableEngine. Registration validates and copies the limits
/// immediately. Restart the host to change them. For example, set ContinuationMaxRecordsPerInstance
/// to one and ContinuationExtraRecordLimit to zero to process a single record per visit.
/// </remarks>
public sealed class DurableEngineHostOptions
{
    /// <summary>Gets the host-local and distributed execution limits for this engine.</summary>
    /// <remarks>Workers agree on scope, classes, window and policy identity. Host-local numerical
    /// limits can differ. A custom policy can restrict admission on this host only.</remarks>
    public ExecutionResourceCatalog ExecutionResources { get; init; } = ExecutionResourceCatalog.Empty;

    /// <summary>Gets structured execution limits for this host.</summary>
    public StructuredExecutionHostOptions StructuredExecution { get; init; } = null!;

    /// <summary>Gets the durable resource-pool catalog for this host.</summary>
    public DurableResourcePoolOptions ResourcePools { get; init; } = null!;

    /// <summary>
    /// Gets the positive maximum count of retryable failures per delivery generation.
    /// Saved with each new external workflow publication. Existing publications retain their limit.
    /// </summary>
    public int WorkflowEventFailureLimit { get; init; } = DurableWorkflowOutboundEventCodec.DefaultFailureLimit;

    /// <summary>Gets the local operating policy. Omission uses the documented defaults.</summary>
    /// <remarks>Registration validates and freezes all values. Restart this host to change them.</remarks>
    public DurableHostPolicyOptions OperatingPolicy { get; init; } = new();

    /// <summary>Gets the worker limit shared by ordinary continuations and expired-owner recovery. Defaults to 8.</summary>
    /// <remarks>
    /// Positive. The sum with <see cref="ContinuationExtraRecordLimit"/> must fit in <see cref="int"/>.
    /// Raising this limit can reduce queue delay at the cost of more concurrent database work.
    /// Inline advancement and per-instance step parallelism have separate limits.
    /// </remarks>
    public int ContinuationWorkerConcurrency { get; init; } =
        ContinuationGroupingOptions.Default.ContinuationWorkerConcurrency;

    /// <summary>Gets the maximum continuation records for one instance in a single visit. Defaults to 3.</summary>
    /// <remarks>
    /// Positive. One disables supplemental records. Larger values can reduce repeated visits
    /// for the same instance when the selected store supports grouping and extra capacity is available.
    /// A store without grouping support admits only one record per instance.
    /// </remarks>
    public int ContinuationMaxRecordsPerInstance { get; init; } =
        ContinuationGroupingOptions.Default.ContinuationMaxRecordsPerInstance;

    /// <summary>Gets the maximum number of supplemental continuation records across the pump. Defaults to 4.</summary>
    /// <remarks>
    /// Nonnegative. Zero disables supplemental records. The sum with <see cref="ContinuationWorkerConcurrency"/>
    /// must fit in <see cref="int"/>. Lower this limit to reduce lease exposure during worker loss.
    /// Supplemental records grant no additional execution capacity.
    /// </remarks>
    public int ContinuationExtraRecordLimit { get; init; } =
        ContinuationGroupingOptions.Default.ContinuationExtraRecordLimit;

    /// <summary>Gets the maximum records in one ordinary continuation claim. Defaults to 8.</summary>
    /// <remarks>
    /// Positive. One restricts each read to a single record. The caller's batch limit and free
    /// worker and record capacity may reduce the read further. Smaller reads can increase database calls.
    /// This limit does not affect timer, inbox, outbox dispatch or expired-owner scans.
    /// </remarks>
    public int ContinuationMaxRecordsPerClaim { get; init; } =
        ContinuationGroupingOptions.Default.ContinuationMaxRecordsPerClaim;

    internal ValidatedDurableEngineHostOptions ValidateAndCopy()
    {
        ArgumentNullException.ThrowIfNull(ExecutionResources);
        Engine.Durable.Definitions.DurableDefinitionRegistry.ValidateResources(ExecutionResources);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(WorkflowEventFailureLimit);
        var grouping = new ContinuationGroupingOptions(ContinuationWorkerConcurrency,
            ContinuationMaxRecordsPerInstance, ContinuationExtraRecordLimit, ContinuationMaxRecordsPerClaim);
        grouping.Validate();
        ArgumentNullException.ThrowIfNull(OperatingPolicy);
        var policy = OperatingPolicy.Values;
        policy.Validate();
        ArgumentNullException.ThrowIfNull(StructuredExecution);
        ArgumentNullException.ThrowIfNull(ResourcePools);
        ArgumentNullException.ThrowIfNull(ResourcePools.PartitionId);
        ArgumentNullException.ThrowIfNull(ResourcePools.Pools);

        if (StructuredExecution.MaxConcurrentExecutionPathsPerInstance <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(StructuredExecution),
                StructuredExecution.MaxConcurrentExecutionPathsPerInstance,
                "The execution-path limit must be positive.");
        }

        ArgumentNullException.ThrowIfNull(StructuredExecution.StepThrottles);
        var throttleTypes = new HashSet<Type>();
        var throttles = new List<StepExecutionThrottle>();
        foreach (var throttle in StructuredExecution.StepThrottles)
        {
            ArgumentNullException.ThrowIfNull(throttle);
            if (!throttleTypes.Add(throttle.StepType))
            {
                throw new ArgumentException(
                    $"StepThrottles contains duplicate exact step type '{throttle.StepType.FullName}'.",
                    nameof(StructuredExecution));
            }

            throttles.Add(throttle);
        }

        var structured = new StructuredExecutionHostOptions
        {
            MaxConcurrentExecutionPathsPerInstance =
                StructuredExecution.MaxConcurrentExecutionPathsPerInstance,
            StepThrottles = Array.AsReadOnly(throttles.ToArray())
        };
        var pools = new Dictionary<string, DurableResourcePoolDefinition>(StringComparer.Ordinal);
        foreach (var pool in ResourcePools.Pools)
        {
            ArgumentNullException.ThrowIfNull(pool);
            if (!pools.TryAdd(pool.Name.Value, pool))
            {
                throw new ArgumentException(
                    $"ResourcePools contains duplicate name '{pool.Name.Value}'.",
                    nameof(ResourcePools));
            }
        }

        return new ValidatedDurableEngineHostOptions(
            structured,
            ExecutionResources,
            WorkflowEventFailureLimit,
            grouping,
            policy,
            ResourcePools.PartitionId,
            new Dictionary<string, DurableResourcePoolDefinition>(pools, StringComparer.Ordinal));
    }
}

internal sealed record ValidatedDurableEngineHostOptions(
    StructuredExecutionHostOptions StructuredExecution,
    ExecutionResourceCatalog ExecutionResources,
    int WorkflowEventFailureLimit,
    ContinuationGroupingOptions Grouping,
    DurableWorkerPolicy OperatingPolicy,
    ResourceGovernancePartitionId PartitionId,
    IReadOnlyDictionary<string, DurableResourcePoolDefinition> ResourcePools);
