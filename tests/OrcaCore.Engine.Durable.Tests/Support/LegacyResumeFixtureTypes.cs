using OrcaCore;

// Names and assembly identity deliberately match the captured old writer.
public sealed class LegacyState { public int Value { get; set; } }
public sealed class LegacyPayload { public string Value { get; set; } = ""; }
public static class LegacyContracts
{
    public static readonly WorkflowEventContract<LegacyPayload> Typed = WorkflowEventContract<LegacyPayload>.Create(EventName.Create("legacy-resume"), new EventContractVersion(7));
    public static readonly CorrelationId Correlation = CorrelationId.Create("legacy-R");
}
public sealed class LegacyObservation { public int Calls; public EventEnvelope? Envelope; public string? Value; public Exception? Error; }
public sealed class LegacyWaitStep : IStep<LegacyState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<LegacyState> c, CancellationToken t) => ValueTask.FromResult<StepResult>(new StepResult.WaitForEvent(LegacyContracts.Typed, LegacyContracts.Correlation));
}
public sealed class LegacyConsumer(LegacyObservation observation) : IStep<LegacyState>
{
    public ValueTask<StepResult> ExecuteAsync(StepContext<LegacyState> c, CancellationToken t)
    {
        observation.Calls++;
        observation.Envelope = c.ResumedEvent;
        try { observation.Value = c.ResumedEvent!.GetPayload(LegacyContracts.Typed).Value; }
        catch (Exception e) { observation.Error = e; }
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
}
