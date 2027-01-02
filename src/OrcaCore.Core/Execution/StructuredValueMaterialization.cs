using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Internal;

namespace OrcaCore.Core.Execution;

internal sealed record StructuredSerializedValue
{
    public StructuredSerializedValue(Type declaredType, string schemaIdentity, byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        ArgumentException.ThrowIfNullOrWhiteSpace(schemaIdentity);
        ArgumentNullException.ThrowIfNull(payload);

        DeclaredType = declaredType;
        SchemaIdentity = schemaIdentity;
        Payload = payload.ToArray();
    }

    public Type DeclaredType { get; }

    public string SchemaIdentity { get; }

    public byte[] Payload { get; }
}

internal static class BranchInputMaterializer
{
    public static StructuredSerializedValue Materialize(
        CompiledBranchInputPlan inputPlan,
        object parentState,
        Func<Delegate, object?, object?>? invokeProjector = null)
    {
        ArgumentNullException.ThrowIfNull(inputPlan);
        ArgumentNullException.ThrowIfNull(parentState);
        if (!inputPlan.ParentStateType.IsInstanceOfType(parentState))
        {
            throw new ArgumentException(
                $"Parent state must be assignable to '{inputPlan.ParentStateType.FullName}'.",
                nameof(parentState));
        }

        var snapshot = StructuredInvocationCache.CreateParentSnapshot(
            inputPlan.ParentStateType,
            parentState);
        // The caller may classify a fault from the authored projector. Snapshot, type and
        // codec faults stay outside that call.
        var projected = invokeProjector is null
            ? StructuredInvocationCache.Invoke(inputPlan.Projector, snapshot)
            : invokeProjector(inputPlan.Projector, snapshot);
        if (projected is not null && !inputPlan.BranchStateType.IsInstanceOfType(projected))
        {
            throw new InvalidOperationException(
                $"Branch input projector returned '{projected.GetType().FullName}', expected " +
                $"'{inputPlan.BranchStateType.FullName}'.");
        }

        return new StructuredSerializedValue(
            inputPlan.BranchStateType,
            inputPlan.BranchStateSchemaIdentity,
            CoreWorkflowValueCodec.Serialize(
            projected,
            inputPlan.BranchStateType));
    }
}

internal static class BranchResultMaterializer
{
    internal static byte[] Serialize(object? result, Type declaredType, int maximumBytes)
    {
        return FixedWorkflowValueCodec.Serialize(result, declaredType, out _, CheckEncodedLength);

        void CheckEncodedLength(int length)
        {
            if (length > maximumBytes)
            {
                throw new StructuredExecutionLimitException(
                    StructuredExecutionLimitCodes.SerializedResultExceeded,
                    $"Serialized structured result is {length} bytes, exceeding the configured limit of {maximumBytes} bytes.");
            }
        }
    }
}
