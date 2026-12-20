using OrcaCore.Abstractions.Primitives;
using OrcaCore.Core.Building;

namespace OrcaCore.Core.Compilation;

// Kept together so schema diagnostics and their complete authoring closure share one owner.
internal static partial class DefinitionCompiler
{
    private sealed class RequiredTypes : List<(Type Type, string Path)>
    {
        // Wait payloads are input contracts. They must validate but were never
        // included in the persisted definition fingerprint.
        internal List<(Type Type, string Path)> Inbound { get; } = [];
        internal List<WorkflowEventBinding> Events { get; } = [];
        internal List<WorkflowValueBinding> Values { get; } = [];

        internal void Value(Type type, string path)
        {
            Add((type, path));
            Values.Add(new WorkflowValueBinding(path, type));
        }

        internal void Event(WorkflowEventContract descriptor, Type? type, string path, bool writer)
        {
            if (type is not null)
            {
                var payload = (type, $"{path}/payload");
                if (writer) Add(payload);
                else Inbound.Add(payload);
            }

            Events.Add(new WorkflowEventBinding(descriptor.EventName.Value, descriptor.Version.Value, type,
                writer, path + (writer ? "/publish" : "/wait")));
        }
    }

    private static IReadOnlyDictionary<Type, string> ValidateTypeContracts<TState>(
        SelectedWorkflowAuthoring<TState> authoring,
        List<ValidationError> errors,
        out WorkflowContractManifest? contracts)
    {
        var requiredTypes = new RequiredTypes { (typeof(TState), "root/state") };
        CollectTypes(authoring.RootNodes, "root", requiredTypes);

        var schemaIdentities = new Dictionary<Type, string>();
        var seen = new HashSet<Type>();
        foreach (var required in requiredTypes.Concat(requiredTypes.Inbound))
        {
            if (!seen.Add(required.Type))
            {
                continue;
            }

            try
            {
                if (!authoring.TypeSerializerRegistry.TryGetSchemaIdentity(required.Type, out var schemaIdentity) ||
                    string.IsNullOrWhiteSpace(schemaIdentity))
                {
                    errors.Add(Error(
                        DefinitionCompilerCodes.SerializerUnavailable,
                        $"No serializer schema is registered for '{required.Type.FullName}'.",
                        required.Path));
                    continue;
                }

                _ = WorkflowWireSchema.Describe(required.Type);
                if (!requiredTypes.Inbound.Contains(required)) schemaIdentities.Add(required.Type, schemaIdentity);
            }
            catch (global::OrcaCore.Internal.WorkflowJsonContractException exception)
            {
                errors.Add(Error(exception.DiagnosticCode, exception.Message, required.Path));
            }
            catch (Exception exception) when (exception is NotSupportedException or InvalidOperationException)
            {
                errors.Add(Error(DefinitionCompilerCodes.SerializerUnavailable, exception.Message, required.Path));
            }
        }

        // Internal snapshot metadata is required, but does not enter the established schema/fingerprint input.
        if (errors.Count == 0 && global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal() is not null)
            ValidateSnapshotContracts(authoring.RootNodes, "root", errors);
        contracts = null;
        if (errors.Count == 0)
        {
            var input = authoring.RootNodes.OfType<SelectedInitAuthoringNode<TState>>().Single().InputType;
            var output = authoring.RootNodes.OfType<SelectedEndAuthoringNode<TState>>().SingleOrDefault()?.OutputType;
            contracts = new WorkflowContractManifest(authoring.Mode,
                [new("root/input", input), new("root/state", typeof(TState)), new("root/output", output), .. requiredTypes.Values],
                requiredTypes.Events,
                authoring.RootNodes.OfType<SelectedSubscriptionAuthoringNode<TState>>().Select(n => n.Declaration));
        }
        return schemaIdentities;
    }

    private static void ValidateSnapshotContracts<TState>(
        IReadOnlyList<SelectedAuthoringNode<TState>> nodes, string path, List<ValidationError> errors)
    {
        for (var index = 0; index < nodes.Count; index++)
        {
            var nodePath = $"{path}/{index}";
            switch (nodes[index])
            {
                case SelectedForEachAuthoringNode<TState> forEach:
                    var snapshotType = global::OrcaCore.Core.Execution.ClosedForEachBindings.For(forEach.Partitioner).SnapshotType;
                    try { _ = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.ResolveContract(snapshotType); }
                    catch (global::OrcaCore.Internal.WorkflowJsonContractException exception)
                    { errors.Add(Error(exception.DiagnosticCode, exception.Message, $"{nodePath}/item-snapshot")); }
                    break;
                case SelectedIfAuthoringNode<TState> conditional:
                    ValidateSnapshotContracts(conditional.Then, $"{nodePath}/then", errors);
                    ValidateSnapshotContracts(conditional.Else, $"{nodePath}/else", errors);
                    break;
                case SelectedWhileAuthoringNode<TState> loop:
                    ValidateSnapshotContracts(loop.Body, $"{nodePath}/body", errors);
                    break;
                case SelectedResourceLeaseAuthoringNode<TState> lease:
                    ValidateSnapshotContracts(lease.Body, $"{nodePath}/lease", errors);
                    break;
            }
        }
    }

    private static void CollectTypes<TState>(
        IReadOnlyList<SelectedAuthoringNode<TState>> nodes,
        string path,
        RequiredTypes requiredTypes)
    {
        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            var nodePath = $"{path}/{index}";
            switch (node)
            {
                case SelectedInitAuthoringNode<TState> init:
                    requiredTypes.Add((init.InputType, $"{nodePath}/input"));
                    break;
                case SelectedEndAuthoringNode<TState> end when end.OutputType is not null:
                    requiredTypes.Add((end.OutputType, $"{nodePath}/output"));
                    break;
                case SelectedSubscriptionAuthoringNode<TState> interest:
                    foreach (var member in interest.Declaration.Contracts)
                        if (member.BoundPayloadType is { } type)
                            requiredTypes.Inbound.Add((type, $"{nodePath}/member"));
                    break;
                case SelectedSubscriptionWaitAuthoringNode<TState> shared:
                    for (var i = 0; i < shared.Binding.Contracts.Count; i++)
                    {
                        var member = shared.Binding.Contracts[i];
                        requiredTypes.Event(member, member.BoundPayloadType, $"{nodePath}/members/{i}", writer: false);
                    }
                    break;
                case SelectedWaitAuthoringNode<TState> wait:
                    requiredTypes.Event(wait.EventContract, wait.EventContract.BoundPayloadType, nodePath, writer: false);
                    break;
                case SelectedPublishAuthoringNode<TState> publish:
                    requiredTypes.Event(publish.EventContract, publish.PayloadType, nodePath, writer: true);
                    break;
                case SelectedIfAuthoringNode<TState> conditional:
                    CollectTypes(conditional.Then, $"{nodePath}/then", requiredTypes);
                    CollectTypes(conditional.Else, $"{nodePath}/else", requiredTypes);
                    break;
                case SelectedWhileAuthoringNode<TState> loop:
                    CollectTypes(loop.Body, $"{nodePath}/body", requiredTypes);
                    break;
                case SelectedResourceLeaseAuthoringNode<TState> lease:
                    CollectTypes(lease.Body, $"{nodePath}/lease", requiredTypes);
                    break;
                case SelectedStructuredScopeAuthoringNode<TState> scope:
                    requiredTypes.Value(scope.ResultType, $"{nodePath}/result");
                    CollectBranchTypes(scope.Branches, nodePath, requiredTypes);

                    break;
                case SelectedForEachAuthoringNode<TState> forEach:
                    requiredTypes.Value(forEach.ItemType, $"{nodePath}/item");
                    requiredTypes.Value(forEach.ItemStateType, $"{nodePath}/item-state");
                    requiredTypes.Value(forEach.ResultType, $"{nodePath}/result");
                    CollectBranchInstructionTypes(forEach.Body, $"{nodePath}/item", requiredTypes);
                    break;
            }
        }
    }

    private static void CollectBranchTypes(
        IReadOnlyList<StructuredBranchAuthoring> branches,
        string path,
        RequiredTypes requiredTypes)
    {
        foreach (var branch in branches)
        {
            var segment = branch.BranchId.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
            var branchPath = $"{path}/branches/{segment}";
            requiredTypes.Value(branch.BranchStateType, $"{branchPath}/state");
            CollectBranchInstructionTypes(branch.Instructions, branchPath, requiredTypes);
        }
    }

    private static void CollectBranchInstructionTypes(
        IReadOnlyList<BranchAuthoringInstruction> instructions,
        string path,
        RequiredTypes requiredTypes)
    {
        for (var index = 0; index < instructions.Count; index++)
        {
            switch (instructions[index])
            {
                case BranchReturnAuthoringInstruction result:
                    requiredTypes.Values.Add(new WorkflowValueBinding($"{path}/{index}/return", result.ResultType));
                    break;
                case BranchWaitAuthoringInstruction wait:
                    requiredTypes.Event(wait.EventContract, wait.EventContract.BoundPayloadType, $"{path}/{index}", writer: false);
                    break;
                case BranchPublishAuthoringInstruction publish:
                    requiredTypes.Event(publish.EventContract, publish.PayloadType, $"{path}/{index}", writer: true);
                    break;
                case BranchStructuredScopeAuthoringInstruction nested:
                {
                    var nestedPath = $"{path}/{index}";
                    requiredTypes.Value(nested.ParentStateType, $"{nestedPath}/parent-state");
                    requiredTypes.Value(nested.ResultType, $"{nestedPath}/result");
                    CollectBranchTypes(nested.Branches, nestedPath, requiredTypes);
                    break;
                }
                case BranchIfAuthoringInstruction conditional:
                    CollectBranchInstructionTypes(conditional.Then, $"{path}/{index}/then", requiredTypes);
                    CollectBranchInstructionTypes(conditional.Else, $"{path}/{index}/else", requiredTypes);
                    break;
                case BranchResourceLeaseAuthoringInstruction lease:
                    CollectBranchInstructionTypes(lease.Body, $"{path}/{index}/lease", requiredTypes);
                    break;
            }
        }
    }

}
