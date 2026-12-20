namespace OrcaCore.Core.Compilation;

/// <summary>A passive interest. Its optional correlation is resolved at successful Init.</summary>
internal sealed class CompiledSubscription(SubscriptionBinding binding, Delegate? selector)
{
    internal SubscriptionBinding Binding => binding;
    internal EventName Name => binding.Name;
    internal IReadOnlyList<WorkflowEventContract> Contracts => binding.Contracts;
    internal Type Family => binding.Family;
    internal Delegate? Selector { get; } = selector;
    internal string BindingDigest => binding.Digest;

    internal CorrelationId? Resolve<TState>(TState state)
    {
        if (Selector is null) return null;
        global::OrcaCore.Internal.FixedWorkflowValueCodec.Serialize(state, typeof(TState), out var detached);
        var resolve = (Func<ReadOnlyStateSnapshot<TState>, CorrelationId>)Selector;
        return resolve(new ReadOnlyStateSnapshot<TState>((TState)detached!))
            ?? throw new InvalidOperationException("A subscription correlation selector returned null.");
    }
}
