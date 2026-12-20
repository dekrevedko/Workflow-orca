namespace OrcaCore.Engine.Ephemeral.Execution;

// Only public ingress checks this scope. Internal continuations and controls
// must still enter the reader while it supervises an author's invocation.
internal sealed class AuthoredInvocation : IDisposable
{
    private static readonly AsyncLocal<AuthoredInvocation?> Current = new();
    private readonly AuthoredInvocation? parent = Current.Value;
    private EphemeralInstanceLifetime? owner;

    internal AuthoredInvocation(EphemeralInstanceLifetime lifetime)
    {
        owner = lifetime;
        Current.Value = this;
    }

    internal static bool Contains(EphemeralInstanceLifetime target)
    {
        for (var scope = Current.Value; scope is not null; scope = scope.parent)
            if (ReferenceEquals(Volatile.Read(ref scope.owner), target)) return true;
        return false;
    }

    public void Dispose()
    {
        // A child task can capture this context and outlive the callback.
        Volatile.Write(ref owner, null);
        Current.Value = parent;
    }
}
