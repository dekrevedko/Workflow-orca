using OrcaCore.Abstractions.Primitives;
using OrcaCore.Core.Building;

namespace OrcaCore.Core.Compilation;

internal static partial class DefinitionCompiler
{
    private static void ValidateSubscriptions<TState>(
        IReadOnlyList<SelectedAuthoringNode<TState>> root, List<ValidationError> errors)
    {
        var declared = new Dictionary<EventName, (CompiledSubscription Subscription, string Path)>();
        var members = new HashSet<WorkflowEventContract>();
        var used = new HashSet<EventName>();
        var prefix = true;

        Visit(root, "root", insideLease: false);
        foreach (var (name, declaration) in declared)
            if (!used.Contains(name))
                Reject("A subscription requires at least one matching Wait.", declaration.Path);

        void Reject(string message, string path) =>
            errors.Add(Error(DefinitionCompilerCodes.UnsupportedInstruction, message, path));

        void Visit(IReadOnlyList<SelectedAuthoringNode<TState>> nodes, string path, bool insideLease)
        {
            for (var index = 0; index < nodes.Count; ++index)
            {
                var node = nodes[index];
                var location = $"{path}/{index}";
                if (node is SelectedSubscriptionAuthoringNode<TState> interest)
                {
                    if (!prefix || path != "root" || index == 0)
                        Reject("Subscribe must be in the consecutive root prefix immediately after Init.", location);
                    var declaration = interest.Declaration;
                    if (!declared.TryAdd(declaration.Name, (declaration, location)))
                        Reject("A subscription name must be unique within its workflow.", location);
                    if (declaration.Contracts.Count == 0)
                        Reject("A subscription must have a concrete event contract.", location);
                    foreach (var member in declaration.Contracts)
                    {
                        if (member.BoundPayloadType is not { IsInterface: false, IsAbstract: false } type ||
                            !declaration.Family.IsAssignableFrom(type))
                            Reject("Each member requires a concrete typed reader assignable to its family.", location);
                        if (!members.Add(member))
                            Reject("A name and version can appear only once across shared subscriptions.", location);
                    }
                    continue;
                }

                if (node is not SelectedInitAuthoringNode<TState>) prefix = false;
                switch (node)
                {
                    case SelectedSubscriptionWaitAuthoringNode<TState> wait:
                        if (insideLease)
                            Reject("Subscription waits cannot occur inside a resource lease.", location);
                        if (!declared.TryGetValue(wait.Binding.Name, out var match) ||
                            !match.Subscription.Binding.Equivalent(wait.Binding))
                            Reject("A subscription wait requires the exact declared name, family and members.", location);
                        else used.Add(wait.Binding.Name);
                        break;
                    case SelectedIfAuthoringNode<TState> conditional:
                        Visit(conditional.Then, $"{location}/then", insideLease);
                        Visit(conditional.Else, $"{location}/else", insideLease);
                        break;
                    case SelectedWhileAuthoringNode<TState> loop:
                        Visit(loop.Body, $"{location}/body", insideLease);
                        break;
                    case SelectedResourceLeaseAuthoringNode<TState> lease:
                        Visit(lease.Body, $"{location}/lease", insideLease: true);
                        break;
                }
            }
        }
    }
}
