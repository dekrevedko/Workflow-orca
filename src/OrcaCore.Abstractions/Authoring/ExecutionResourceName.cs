namespace OrcaCore;

/// <summary>An ordinal dependency name shared by ordinary named step invocations.</summary>
public sealed record ExecutionResourceName
{
    private ExecutionResourceName(string value) => Value = Validate(value);
    public string Value { get; }
    public static ExecutionResourceName Create(string value) => new(value);
    public override string ToString() => Value;

    internal static string Validate(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.Trim() != value || value.Contains('\0'))
            throw new ArgumentException("Names must have no surrounding whitespace or embedded NUL.", nameof(value));
        return value;
    }
}

/// <summary>Declares one ordinary resource on this exact named step type.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class UsesResourceAttribute(string resource, string? workloadClass = null) : Attribute
{
    public ExecutionResourceName Resource { get; } = ExecutionResourceName.Create(resource);
    public string? WorkloadClass { get; } = workloadClass is null ? null : ExecutionResourceName.Validate(workloadClass);
}

public enum ExecutionResourceIssueReason
{
    MissingKey, UnknownClass, UnsupportedScope, UnsupportedProvider, IncompatibleProfile, LegacyThrottleConflict
}

public sealed record ExecutionResourceIssue(
    ExecutionResourceName Resource, string? WorkloadClass, ExecutionResourceIssueReason Reason);

internal sealed record ExecutionResourceBinding(ExecutionResourceName Resource, string? WorkloadClass);
