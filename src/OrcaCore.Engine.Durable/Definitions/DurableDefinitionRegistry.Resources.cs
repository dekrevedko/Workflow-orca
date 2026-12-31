using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using OrcaCore.Hosting;

namespace OrcaCore.Engine.Durable.Definitions;

internal sealed partial class DurableDefinitionRegistry
{
    internal static bool SameResources(ExecutionResourceCatalog left, ExecutionResourceCatalog right) =>
        left.EquivalentTo(right);

    internal static void ValidateResources(ExecutionResourceCatalog catalog)
    {
        if (catalog.Profiles.Values.Any(profile => profile.Distributed && profile.Custom is not null))
            throw new NotSupportedException("Distributed resources require a built-in admission policy.");
    }

    // The profile belongs to a partition and resource, including across different
    // workflow definitions. The catalog itself fences the store incarnation.
    private (string Key, string Canonical) RequiredProfile(ExecutionResourceBinding binding)
    {
        var policy = AdmissionPolicy(binding);
        var partition = Partition ?? throw new InvalidOperationException("Missing execution resource partition.");
        var key = FormattableString.Invariant($"execution-resource/{partition.Length}:{partition}/{policy.Name}");
        if (policy.Local) return (key, policy.Revision);
        var canonical = FormattableString.Invariant(
            $"distributed/v1/{policy.Ceiling}/{policy.Starts}/{policy.Window.Ticks}/{policy.PerLane}/{policy.Revision}");
        return (key, canonical);
    }

    internal WorkflowContractCandidate Candidate(WorkflowContractCandidate candidate, object definition)
    {
        var bound = Contracts?.Effects.Bind(candidate, definition) ?? candidate;
        var required = ((WorkflowDefinitionRuntimeMetadata)definition).ResourceSteps
            .Select(step => step.Policy.Resource!).DistinctBy(binding => binding.Resource)
            .OrderBy(binding => binding.Resource.Value, StringComparer.Ordinal).Select(RequiredProfile).ToArray();
        return required.Length == 0 ? bound : bound with { HostBindings = required };
    }

    internal DefinitionHostCompatibilityFailure.ExecutionResources? ResourceFailure(
        object definition, IWorkflowEventStore store, string? conflict = null)
    {
        List<ExecutionResourceIssue> issues = [];
        foreach (var step in ((WorkflowDefinitionRuntimeMetadata)definition).ResourceSteps)
        {
            var binding = step.Policy.Resource!;
            void Add(ExecutionResourceIssueReason reason) =>
                issues.Add(new(binding.Resource, binding.WorkloadClass, reason));
            if (store is not IOrdinaryAdmissionStore || Contracts is null || Partition is null)
            {
                Add(ExecutionResourceIssueReason.UnsupportedProvider);
                continue;
            }
            if (stepThrottles.IsConfigured(step.StepType)) Add(ExecutionResourceIssueReason.LegacyThrottleConflict);
            if (!ExecutionResources.Profiles.TryGetValue(binding.Resource, out var profile))
                Add(ExecutionResourceIssueReason.MissingKey);
            else if (binding.WorkloadClass is { } name && !profile.Classes.ContainsKey(name))
                Add(ExecutionResourceIssueReason.UnknownClass);
            else if (conflict is not null)
            {
                var expected = RequiredProfile(binding);
                if (expected.Key == conflict || Contracts.Set.Read?.Invoke(expected.Key) is { } stored &&
                    stored != expected.Canonical) Add(ExecutionResourceIssueReason.IncompatibleProfile);
            }
        }
        return issues.Count == 0 ? null : new(issues);
    }
}
