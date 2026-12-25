using System.Collections.Frozen;

namespace OrcaCore.Hosting;

/// <summary>Immutable ordinary execution limits shared by workflows on one engine host.</summary>
public sealed class ExecutionResourceCatalog
{
    internal FrozenDictionary<ExecutionResourceName, ExecutionResourceProfile> Profiles { get; }
    private ExecutionResourceCatalog(ExecutionResourceCatalogBuilder builder) => Profiles = builder.Freeze();
    public static ExecutionResourceCatalog Empty { get; } = new(new ExecutionResourceCatalogBuilder());

    public static ExecutionResourceCatalog Create(Action<ExecutionResourceCatalogBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new ExecutionResourceCatalogBuilder();
        configure(builder);
        var catalog = new ExecutionResourceCatalog(builder);
        return catalog.Profiles.Count == 0 ? Empty : catalog;
    }

    internal bool EquivalentTo(ExecutionResourceCatalog other) =>
        Profiles.Count == other.Profiles.Count && Profiles.All(pair =>
            other.Profiles.TryGetValue(pair.Key, out var profile) && pair.Value.EquivalentTo(profile));
}

public sealed class ExecutionResourceCatalogBuilder
{
    internal ExecutionResourceCatalogBuilder() { }
    private readonly Dictionary<ExecutionResourceName, ExecutionResourceScopeBuilder> entries = [];

    public ExecutionResourceScopeBuilder For(ExecutionResourceName resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        var scope = new ExecutionResourceScopeBuilder(resource);
        entries.Add(resource, scope);
        return scope;
    }

    internal FrozenDictionary<ExecutionResourceName, ExecutionResourceProfile> Freeze() =>
        entries.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.Freeze());
}

public sealed class ExecutionResourceScopeBuilder
{
    private readonly ExecutionResourceName name;
    private ExecutionResourceProfileBuilder? profile;
    internal ExecutionResourceScopeBuilder(ExecutionResourceName name) => this.name = name;
    public ExecutionResourceProfileBuilder OnThisHost() => Select(false);
    public ExecutionResourceProfileBuilder Distributed() => Select(true);
    private ExecutionResourceProfileBuilder Select(bool distributed)
    {
        if (profile is not null) throw new ArgumentException($"Duplicate scope for {name}.");
        return profile = new(name, distributed);
    }

    internal ExecutionResourceProfile Freeze() =>
        profile?.Freeze() ?? throw new ArgumentException($"Select a scope for {name}.");
}

public sealed class ExecutionResourceProfileBuilder
{
    private readonly ExecutionResourceName name;
    private readonly bool distributed;
    private int? ceiling;
    private StartWindow? rate;
    private PolicyRegistration? custom;
    private readonly Dictionary<string, ExecutionResourceClassBuilder> classes = new(StringComparer.Ordinal);

    internal ExecutionResourceProfileBuilder(ExecutionResourceName name, bool distributed)
    {
        this.name = name;
        this.distributed = distributed;
    }

    public ExecutionResourceProfileBuilder MaxConcurrent(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (ceiling.HasValue) throw new ArgumentException($"Duplicate concurrent limit for {name}.");
        ceiling = maximum;
        return this;
    }

    public ExecutionResourceProfileBuilder MaxStarts(int count, TimeSpan interval) => Window(count, interval, false);
    public ExecutionResourceProfileBuilder MaxStartsPerLane(int count, TimeSpan interval) => Window(count, interval, true);
    private ExecutionResourceProfileBuilder Window(int count, TimeSpan interval, bool lanes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        if (interval <= TimeSpan.Zero || interval == TimeSpan.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(interval));
        if (rate is not null) throw new ArgumentException($"Only one rate limit is allowed for {name}.");
        rate = new(count, interval, lanes);
        return this;
    }

    public ExecutionResourceClassBuilder ForClass(string workloadClass)
    {
        var builder = new ExecutionResourceClassBuilder();
        classes.Add(ExecutionResourceName.Validate(workloadClass), builder);
        return builder;
    }

    public ExecutionResourceProfileBuilder WithPolicy(string id, int version, string configurationDigest, IAdmissionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        if (custom is not null) throw new ArgumentException($"Duplicate policy for {name}.");
        custom = new(ExecutionResourceName.Validate(id), version, ExecutionResourceName.Validate(configurationDigest), policy);
        return this;
    }

    internal ExecutionResourceProfile Freeze()
    {
        if (!ceiling.HasValue && (rate is null || rate.PerLane))
            throw new ArgumentException($"Configure concurrency or a total start limit for {name}.");
        if (classes.Values.Any(c => c.Limit > ceiling.GetValueOrDefault()))
            throw new ArgumentException($"Class limits require a sufficient shared ceiling for {name}.");
        return new(name, distributed, ceiling, rate, custom,
            classes.ToFrozenDictionary(p => p.Key, p => p.Value.Limit, StringComparer.Ordinal));
    }
}

public sealed class ExecutionResourceClassBuilder
{
    internal ExecutionResourceClassBuilder() { }
    internal int? Limit { get; private set; }
    public void MaxConcurrent(int maximum)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (Limit.HasValue) throw new ArgumentException("Duplicate class ceiling.");
        Limit = maximum;
    }
}

internal sealed record StartWindow(int Count, TimeSpan Interval, bool PerLane);
internal sealed record PolicyRegistration(string Id, int Version, string Digest, IAdmissionPolicy Policy);
internal sealed record ExecutionResourceProfile(ExecutionResourceName Name, bool Distributed, int? Ceiling,
    StartWindow? Rate, PolicyRegistration? Custom, FrozenDictionary<string, int?> Classes)
{
    internal bool EquivalentTo(ExecutionResourceProfile other) =>
        Distributed == other.Distributed && Ceiling == other.Ceiling && Rate == other.Rate &&
        Custom?.Id == other.Custom?.Id && Custom?.Version == other.Custom?.Version &&
        Custom?.Digest == other.Custom?.Digest && Classes.Count == other.Classes.Count &&
        Classes.All(c => other.Classes.TryGetValue(c.Key, out var limit) && limit == c.Value);
}
