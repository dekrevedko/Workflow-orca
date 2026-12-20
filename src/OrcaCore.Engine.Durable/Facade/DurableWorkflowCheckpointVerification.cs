using OrcaCore.Abstractions.Durable;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Internal;

namespace OrcaCore.Engine.Durable;

internal sealed partial class DurableWorkflowDefinitionRegistry
{
    private void VerifyCheckpoint(InstanceBinding instance, DurableExecutionEnvelopeV2 envelope)
    {
        var plan = runtime.ResolvePlan(instance.DefinitionId, instance.DefinitionVersion)
            ?? throw new InvalidDataException("The checkpoint definition is unavailable.");
        var validation = Driver.DurableFiberEnvelopeValidator.Validate(envelope, plan, instance.InstanceId);
        if (!validation.IsValid || instance.DefinitionFingerprint.Value != plan.Fingerprint ||
            envelope.StateContentType != CoreWorkflowValueCodec.Format)
            throw new InvalidDataException(validation.Diagnostic ?? "Checkpoint codec or binding mismatch.");

        if (envelope.Output is { } output)
        {
            var end = plan.Instructions.Single(i => i.Kind == CompiledInstructionKind.End);
            if (end.OutputType is not { } type || output.SchemaIdentity != end.OutputSchemaIdentity ||
                output.TypeName != (type.AssemblyQualifiedName ?? type.FullName ?? type.Name))
                throw new InvalidDataException("Checkpoint output does not match the declared result.");
        }
    }
}
