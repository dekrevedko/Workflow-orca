namespace OrcaCore.Hosting;

/// <summary>Pure, thread-safe allocation rule. Return promptly. A decision can only restrict admission.</summary>
public interface IAdmissionPolicy
{
    AdmissionDecision Evaluate(AdmissionSnapshot snapshot);
}

/// <summary>Demand counts include the candidate. DecisionTime is elapsed coordinator time.</summary>
public sealed record AdmissionSnapshot(ExecutionResourceName Resource, string? WorkloadClass,
    TimeSpan WaitAge, int? FreeSlots, IReadOnlyDictionary<string, int> Demand,
    TimeSpan DecisionTime, long Revision);

[Flags]
public enum AdmissionChange { Capacity = 1, Demand = 2 }

public abstract record AdmissionDecision
{
    private AdmissionDecision() { }
    public sealed record Eligible(TimeSpan ValidFor) : AdmissionDecision;
    public sealed record DeferFor(TimeSpan Delay) : AdmissionDecision;
    public sealed record WaitForChange(AdmissionChange Change, TimeSpan ReviewAfter) : AdmissionDecision;
}
