namespace OrcaCore.Abstractions.Providers;

// Test-only override scoped to one provider store. No host or protocol timestamp
// can substitute for provider time on a production relational store.
internal sealed class InstanceAuthorityClock
{
    internal Func<DateTimeOffset>? TestUtcNow { get; set; }
}
