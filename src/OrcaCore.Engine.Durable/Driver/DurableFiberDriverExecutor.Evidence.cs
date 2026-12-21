using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Definitions;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    // Invoked after the physical decision, outside provider locks. The resulting obligation
    // travels in the exact same fenced append as the retry, wait, completion or exit intent.
    private async ValueTask RecordProtectedEffectAsync(DurableDriverContext context, StructuredExecutionState execution,
        FiberRecord fiber, CompiledInstruction instruction, List<DurableOwnedObligationState> obligations,
        DurableOwnedObligationState lease, PhysicalDispatch? physical, StepResult result, bool timedOut, bool resumed)
    {
        var history = lease.ProtectedEffects ?? new([], []);
        var policies = context.Processor.Definitions?.Contracts?.Effects;
        var rule = policies?.Rule(plan, instruction);
        var failed = result is StepResult.Failed;
        var uncertain = failed || timedOut;
        var pending = history.PendingExternalWork;
        var observations = history.Observations;
        if (physical is { EvidenceCorrelation: { } correlation })
        {
            var coordinate = AdmissionCoordinate(execution, fiber, instruction, lease);
            var scope = $"{physical.Grant.Instance:N}/{context.Processor.Runtime.Partition}/{coordinate.Identity}";
            var dispatch = new DurableProtectedDispatch(physical.Grant.Store, physical.Grant.Boot,
                physical.Grant.Epoch, physical.Grant.Revision, physical.Grant.ControlRevision,
                physical.Id, correlation, physical.Operation, physical.Attempt, physical.Deadline,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope))));
            var issuer = rule?.Issuer;
            ProtectedEffectReceipt? receipt = null;
            string? validator = null;
            if (!timedOut && rule is not null && (failed || rule.TerminalValidator is not null))
            {
                receipt = await ReadProofAsync(policies!, new(rule.Issuer, dispatch, Failed: failed),
                    observations).ConfigureAwait(false);
                if (failed)
                {
                    uncertain = receipt?.Verdict is not (ProtectedVerdict.Rejected or ProtectedVerdict.RolledBack);
                }
                else
                {
                    uncertain = receipt?.Verdict != ProtectedVerdict.Accepted ||
                        string.IsNullOrWhiteSpace(receipt.ExternalIncarnation);
                    if (!uncertain)
                        validator = ProtectedExecutionPolicies.Validator(plan, instruction, rule.TerminalValidator!).Path;
                }
            }
            var observation = new DurableProtectedObservation(dispatch, issuer?.Name ?? "engine",
                issuer?.Version ?? 1, issuer?.Digest ?? plan.Contracts.Digest,
                uncertain ? "Uncertain" : receipt?.Verdict.ToString() ?? "Completed",
                receipt?.Id, receipt?.Reference, receipt?.ExternalIncarnation, ValidationPath: validator);
            observations = [.. observations, observation];
            if (validator is not null) pending = [.. pending, observation];

            // A report is only a wake. Validate the original acceptance against its trusted
            // source under the validating dispatch. A late proof cannot clear elected ambiguity.
            if (resumed && result is StepResult.Completed && !timedOut && policies is not null)
            {
                foreach (var job in history.PendingExternalWork.Where(job => job.ValidationPath == instruction.Path))
                {
                    var original = new ProtectedIssuer(job.Issuer, job.Version, job.PolicyDigest);
                    var terminal = await ReadProofAsync(policies, new(original, dispatch, job), observations)
                        .ConfigureAwait(false);
                    if (terminal?.Verdict != ProtectedVerdict.Terminal || terminal.ExternalIncarnation != job.ExternalIncarnation)
                    {
                        uncertain = true;
                        continue;
                    }
                    observations = [.. observations, new DurableProtectedObservation(dispatch, original.Name,
                        original.Version, original.Digest, "Terminal", terminal.Id, terminal.Reference,
                        terminal.ExternalIncarnation, job.Dispatch.Correlation)];
                    pending = pending.Where(item => item.Dispatch.Correlation != job.Dispatch.Correlation).ToArray();
                }
            }
        }
        else if (rule?.TerminalValidator is not null)
        {
            uncertain = true;
        }
        obligations[obligations.IndexOf(lease)] = lease with
        {
            ProtectedEffects = new(observations, pending),
            LeasePhase = uncertain ? "AmbiguousHeld" : lease.LeasePhase
        };
    }

    private static async ValueTask<ProtectedEffectReceipt?> ReadProofAsync(
        ProtectedExecutionPolicies policies, ProtectedEffectLookup expected, DurableProtectedObservation[] history)
    {
        if (policies.Source(expected.Issuer) is not { } source) return null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            // Bound synchronous adapter prefixes as well as asynchronous reads. A timed-out
            // lookup can finish only a read and has no reference to the workflow mutation.
            var token = limit.Token;
            Task<ProtectedEffectReceipt?> read;
            // An integration performing an independent read cannot inherit a grant, even
            // if it ignores cancellation and finishes after the bounded decision window.
            using (ExecutionContext.SuppressFlow())
                read = Task.Run(async () => await source.ReadAsync(expected, token).ConfigureAwait(false), token);
            var proof = await read.WaitAsync(token).ConfigureAwait(false);
            return proof is not null && source.Issuer == expected.Issuer && proof.Issuer == expected.Issuer &&
                proof.Correlation == expected.Dispatch.Correlation &&
                proof.OccurrenceDigest == expected.Dispatch.OccurrenceDigest &&
                proof.SubmissionCorrelation == expected.Submission?.Dispatch.Correlation &&
                !string.IsNullOrWhiteSpace(proof.Id) && !string.IsNullOrWhiteSpace(proof.Reference) &&
                !history.Any(prior => prior.Issuer == proof.Issuer.Name && prior.Version == proof.Issuer.Version &&
                    prior.PolicyDigest == proof.Issuer.Digest && prior.EvidenceId == proof.Id &&
                    (prior.Dispatch != expected.Dispatch || prior.Verdict != proof.Verdict.ToString() ||
                     prior.Reference != proof.Reference || prior.SubmissionCorrelation != proof.SubmissionCorrelation ||
                     prior.ExternalIncarnation != proof.ExternalIncarnation)) ? proof : null;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Unavailable evidence is an uncertain effect, never an additional business retry.
            return null;
        }
    }
}
