using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Hosting.ResourceLeases;

namespace OrcaCore.ProviderCertification;

/// <summary>Test ledger with one controlled channel and a private rejection receipt store.</summary>
internal static class ProtectedEffectProbe
{
    public static Guid Correlation => ProtectedEffectQuery.CurrentCorrelation;

    public static void Register(IServiceCollection services, Type step,
        Func<Guid, CancellationToken, ValueTask<(string Verdict, Guid Receipt)?>> lookup)
    {
        var issuer = new ProtectedEffectIssuer("test.postings", 1, "single-channel-v1");
        services.AddSingleton(new ProtectedEffectPolicy(step, issuer));
        services.AddSingleton<IProtectedEffectReader>(new LedgerSource(issuer, lookup));
    }

    private sealed class LedgerSource(ProtectedEffectIssuer issuer,
        Func<Guid, CancellationToken, ValueTask<(string Verdict, Guid Receipt)?>> lookup) : IProtectedEffectReader
    {
        public ProtectedEffectIssuer Issuer => issuer;

        public async ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery expected, CancellationToken token)
        {
            if (!expected.Failed || await lookup(expected.Correlation, token) is not { } row) return null;
            var verdict = row.Verdict switch
            {
                "Rejected" => ProtectedEffectVerdict.Rejected,
                "RolledBack" => ProtectedEffectVerdict.RolledBack,
                _ => throw new InvalidDataException("Unknown disposition.")
            };
            return new(issuer, expected.Correlation, expected.OccurrenceDigest, verdict,
                row.Receipt.ToString("N"), $"protected_dispositions/{row.Receipt:N}");
        }
    }
}

/// <summary>Stops a one-step fixture after the retry commit, before the next admission.</summary>
public sealed class ProtectedRetryGate(Func<bool> firstAttemptReturned)
{
    private readonly TaskCompletionSource<string> reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> Reached => reached.Task;
    public void Resume() => resume.TrySetResult();
    public void Register(IServiceCollection services) => services.AddSingleton<IDurableDriverObserver>(new Observer(this));

    private sealed class Observer(ProtectedRetryGate gate) : IDurableDriverObserver
    {
        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation,
            CancellationToken cancellationToken) => gate.Observe(observation, cancellationToken);
    }

    private async ValueTask Observe(DurableDriverSegmentObservation observation, CancellationToken cancellationToken)
    {
        if (observation.Outcome is not ("PolicyBoundary" or "Suspended") ||
            !firstAttemptReturned() || !reached.TrySetResult(observation.Outcome)) return;
        await resume.Task.WaitAsync(cancellationToken);
    }
}
