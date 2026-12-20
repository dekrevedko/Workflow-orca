using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;

namespace OrcaCore.Engine.Durable.Driver;

internal static class DurableFiberEnvelopeValidator
{
    private static bool Matches(DurableSubscription saved, CompiledSubscription declared) =>
        saved.Name == declared.Name.Value && saved.BindingDigest == declared.BindingDigest &&
        (saved.Correlation is null) == (declared.Selector is null) &&
        saved.Members is not null && saved.Members.Length == declared.Contracts.Count &&
        saved.Members.Zip(declared.Contracts).All(pair =>
            pair.First.EventName == pair.Second.EventName.Value && pair.First.Version == pair.Second.Version.Value &&
            pair.First.Nominal == global::OrcaCore.Internal.ResumedPayloadBinding.For(pair.Second) &&
            pair.First.WireDigest == WorkflowWireSchema.Digest(pair.Second.BoundPayloadType));

    internal static DurableFiberEnvelopeValidation Validate(
        DurableExecutionEnvelopeV2 envelope,
        CompiledWorkflowPlan plan,
        InstanceId instanceId)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ArgumentNullException.ThrowIfNull(plan);
        if (envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion)
        {
            return Invalid(
                "SFE-BIND-001",
                $"Envelope format '{envelope.EnvelopeVersion}' is not supported; expected " +
                $"'{DurableExecutionEnvelopeV2.CurrentVersion}'.");
        }

        if (envelope.PlanBinding.CompilerFormatVersion != plan.FormatVersion ||
            !string.Equals(
                envelope.PlanBinding.CompilerProfileId,
                plan.CompilerProfileId,
                StringComparison.Ordinal))
        {
            return Invalid(
                "SFE-BIND-002",
                $"Compiler format/profile '{envelope.PlanBinding.CompilerFormatVersion}/" +
                $"{envelope.PlanBinding.CompilerProfileId}' does not match registered format/profile " +
                $"'{plan.FormatVersion}/{plan.CompilerProfileId}'.");
        }

        if (!envelope.InstanceId.Equals(instanceId) ||
            !envelope.PlanBinding.DefinitionId.Equals(plan.DefinitionId) ||
            !envelope.PlanBinding.DefinitionVersion.Equals(plan.DefinitionVersion))
        {
            return Invalid(
                "SFE-BIND-003",
                "Envelope instance or definition/version binding does not match the registered execution plan.");
        }

        if (!string.Equals(
                envelope.PlanBinding.PlanFingerprint,
                plan.Fingerprint,
                StringComparison.Ordinal))
        {
            return Invalid(
                "SFE-BIND-004",
                $"Envelope plan fingerprint '{envelope.PlanBinding.PlanFingerprint}' does not match " +
                $"registered fingerprint '{plan.Fingerprint}'.");
        }

        if (envelope.PlanBinding.ContractDigest != plan.Contracts.Digest)
        {
            return Invalid("SFE-BIND-005", "Checkpoint contract does not match the registered role-labelled manifest.");
        }

        var retained = envelope.Subscriptions ?? [];
        if (retained.Length != plan.Subscriptions.Count ||
            !retained.Zip(plan.Subscriptions).All(pair => Matches(pair.First, pair.Second)))
            return Invalid("SFE-BIND-006", "Checkpoint subscriptions differ from the registered plan.");

        return new DurableFiberEnvelopeValidation(true, null, null);
    }

    private static DurableFiberEnvelopeValidation Invalid(string code, string diagnostic)
    {
        return new DurableFiberEnvelopeValidation(false, code, diagnostic);
    }
}

internal sealed record DurableFiberEnvelopeValidation(
    bool IsValid,
    string? Code,
    string? Diagnostic);
