using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Execution;

// Only runtime decisions carry this scope. Never resolve a queued command's owner from the
// reader thread. Capture at submission and explicitly restore around the command.
internal sealed class DurableInstanceOwner : IAsyncDisposable
{
    private static readonly AsyncLocal<DurableInstanceOwner?> Slot = new();
    private readonly CancellationTokenSource stopped = new();
    private readonly Task renewal;
    private readonly DurableCommandRuntime runtime;
    private readonly InstanceId instance;
    private volatile ExecutionGrant grant;
    private int retired;
    private int responsive = 1;
    private bool ordinary;
    private bool interruptedRenewal;
    private Driver.DurableContinuationWake? pendingWake;

    // Nested commits share the outer grant. Coalesce their hints until the
    // provider has made this instance available to a new activation.
    internal void WakeOnRelease(Driver.DurableContinuationWake wake) => pendingWake = wake;

    // One renewal per progress observation. A stalled selector cannot be kept
    // alive indefinitely by a healthy timer thread. A supervised body can.
    internal void Pulse() => Interlocked.Exchange(ref responsive, 1);

    private DurableInstanceOwner(DurableCommandRuntime runtime, InstanceId instance, ExecutionGrant grant)
    {
        this.runtime = runtime;
        this.instance = instance;
        this.grant = grant;
        renewal = RenewAsync(stopped.Token);
    }

    internal bool Retry { get; set; }
    private ProtectedPosition? inheritedPosition;
    private bool inspectingEvidence;
    private bool positionVerified;
    internal bool HasPendingConfirmations { get; private init; }
    internal DispatchDecision? Decision { get; private set; }
    internal string? ProtectedAdmission { get; private set; }

    internal IDisposable AdmittingProtected(string operation)
    {
        ProtectedAdmission = operation;
        return new AdmissionScope(this);
    }

    private sealed class AdmissionScope(DurableInstanceOwner owner) : IDisposable
    {
        public void Dispose() => owner.ProtectedAdmission = null;
    }

    internal IDisposable? Deciding(PhysicalDispatch? dispatch, bool timeout)
    {
        if (dispatch is null) return null;
        Decision = new DispatchDecision(dispatch, timeout);
        return new DecisionScope(this);
    }

    private sealed class DecisionScope(DurableInstanceOwner owner) : IDisposable
    {
        public void Dispose() => owner.Decision = null;
    }
    internal ExecutionGrant Grant => grant;
    // Receipts authorize consumption only during this fenced activation. A new
    // owner must re-read the original governance proof before publishing.
    internal Dictionary<Guid, long> VerifiedSettlements { get; } = [];
    internal bool Retired => Volatile.Read(ref retired) != 0;
    internal static DurableInstanceOwner? For(InstanceId instance) =>
        Slot.Value is { } owner && owner.instance.Equals(instance) ? owner : null;

    internal static async ValueTask<DurableInstanceOwner?> TryTakeAsync(DurableCommandRuntime runtime,
        InstanceId instance, InstanceControl control, CancellationToken token, bool driving = false,
        bool inboxHandoff = false)
    {
        ProtectedPosition? position = null;
        var inspecting = false;
        var pendingConfirmations = false;
        var wake = false;
        var taken = await runtime.Authority!.UpdateAuthorityAsync(instance.Value,
            // Definition-less callbacks can adopt an existing partition only for the
            // matched inbox command. They cannot create a binding or run a definition.
            (row, now) =>
            {
                // A foreign inbox observer has no authority here. Decide inside the
                // provider lock without taking a grant or advancing the retry clock.
                if (inboxHandoff && runtime.Partition is { } local && row.Partition is { } bound && local != bound)
                    return null;
                pendingConfirmations = row.PendingConfirmations.Count != 0 && !row.PendingFailure &&
                    row.ElectedStop is null && row.EvidenceCheckAt is null;
                position = row.ProtectedHead;
                inspecting = row.EvidenceCheckAt is not null;
                var grant = (runtime.Partition ?? row.Partition) is { } partition
                    ? row.Take(runtime.Boot, partition, now, control, driving) : null;
                wake = row.ReleasedResources is not null;
                return grant;
            }, token).ConfigureAwait(false);
        if (taken is { Control: not InstanceControl.None }) runtime.RetireLocalWaits(instance.Value, []);
        if (wake) runtime.ContinuationWake?.SignalResource();
        return taken is null ? null : new DurableInstanceOwner(runtime, instance, taken)
            { HasPendingConfirmations = pendingConfirmations, inheritedPosition = position, inspectingEvidence = inspecting };
    }

    // Read the independently stored checkpoint binding under the takeover lock.
    // Subsequent appends within this activation are fenced by that same grant.
    internal async ValueTask<bool> VerifyInheritedPositionAsync(CheckpointWrite? checkpoint, CancellationToken token)
    {
        if (positionVerified) return true;
        if (inheritedPosition is null && !inspectingEvidence &&
            (checkpoint is not { ContentType: DurableExecutionEnvelopeV2.ContentType } saved ||
             (DurableCommitMaterializer.ReadPosition(instance, saved) is { } envelope &&
              !DurableCommitMaterializer.RequiresProtectedPosition(envelope))))
        {
            positionVerified = true;
            return true;
        }
        var valid = checkpoint is not null && inheritedPosition?.Matches(checkpoint) == true;
        if (!valid || inspectingEvidence)
        {
            var current = await runtime.Authority!.UpdateAuthorityAsync(instance.Value, (row, now) =>
            {
                if (!row.Owns(grant, now) || row.ProtectedHead != inheritedPosition) return false;
                if (valid != (row.EvidenceCheckAt is null))
                    row.SettlementHistory.Add(new(Guid.Empty, grant.Boot, row.Floor, grant.Epoch, grant.Epoch,
                        "checkpoint-evidence", valid ? "restored" : "blocked"));
                row.EvidenceCheckAt = valid ? null : row.Floor.AddSeconds(30);
                return valid;
            }, token).ConfigureAwait(false);
            if (!current) return false;
        }
        positionVerified = true;
        return true;
    }

    internal static async Task<T> WithinAsync<T>(DurableInstanceOwner? owner, Func<Task<T>> operation)
    {
        var previous = Slot.Value;
        var previousGrant = GovernanceFence.Owner.Value;
        var previousRevision = GovernanceFence.CurrentRevision.Value;
        GovernanceFence.CurrentRevision.Value = owner is null ? null : () => owner.Grant;
        GovernanceFence.Owner.Value = owner?.Grant;
        Slot.Value = owner;
        try { return await operation().ConfigureAwait(false); }
        finally
        {
            Slot.Value = previous;
            GovernanceFence.Owner.Value = previousGrant;
            GovernanceFence.CurrentRevision.Value = previousRevision;
        }
    }

    private async Task RenewAsync(CancellationToken token)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(10));
        try
        {
            while (await interval.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (Interlocked.Exchange(ref responsive, 0) == 0) break;
                var updated = await runtime.Authority!.UpdateAuthorityAsync(instance.Value,
                    (row, now) => row.Renew(grant, now), token).ConfigureAwait(false);
                if (updated is null) break;
                grant = updated;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        // SqlClient can report cancellation of a blocked renewal as a database
        // error. Disposal can resolve that uncertainty only by releasing the
        // same revision. A renewal that committed without a reply fails that check.
        catch (System.Data.Common.DbException) when (ordinary && token.IsCancellationRequested)
        {
            interruptedRenewal = true;
            return;
        }
        catch (Exception)
        {
            if (ordinary) Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("owner_renewal_uncertain");
        }
        if (token.IsCancellationRequested) return;
        Interlocked.Exchange(ref retired, 1);
        runtime.RequestStepCancellation(instance, epoch: grant.Epoch);
    }

    internal async ValueTask<PhysicalDispatch?> ConfirmOrdinaryAsync(PhysicalDispatch dispatch,
        CancellationToken token, CancellationToken admissionToken)
    {
        if (Retired || runtime.Authority is not IOrdinaryAdmissionStore store) return null;
        ordinary = true;
        // This is an entry check, never a second authorization or charge.
        var current = await store.UpdateAuthorityAsync(instance.Value, (row, now) =>
            !admissionToken.IsCancellationRequested && row.ConfirmOrdinary(dispatch, now), token).ConfigureAwait(false);
        return current && !Retired && !admissionToken.IsCancellationRequested ? dispatch : null;
    }

    internal async ValueTask<PhysicalDispatch?> BeginAsync(long generation, string operation, int attempt,
        bool leased, DateTimeOffset? deadline, CancellationToken token, CancellationToken admissionToken = default)
    {
        if (Retired) return null;
        var entry = new PhysicalDispatch(Guid.CreateVersion7(), grant, generation, operation, attempt, leased, deadline)
        {
            EvidenceCorrelation = leased ? Guid.CreateVersion7() : null
        };
        var allowed = await runtime.Authority!.UpdateAuthorityAsync(instance.Value,
            (row, now) => !admissionToken.IsCancellationRequested && row.Admit(entry, now), token).ConfigureAwait(false);
        return allowed ? entry : null;
    }

    internal ValueTask<bool> ExcludesEntryAsync(long generation, string operation, int ordinal,
        DateTimeOffset? deadline, CancellationToken token) =>
        runtime.Authority!.UpdateAuthorityAsync(instance.Value, (row, now) =>
            row.Owns(grant, now) && row.Attempts?.GetValueOrDefault(operation) is { DispatchAdmitted: false } checkpoint &&
            checkpoint.Generation == generation && checkpoint.Ordinal == ordinal && checkpoint.Deadline == deadline &&
            !row.Activity.Values.Any(a => a.Dispatch.Operation == operation && a.Dispatch.Attempt == ordinal &&
                a.Dispatch.Generation == generation), token);

    internal ValueTask<bool> CanAdmitRetryAsync(long generation, string operation, int ordinal,
        CancellationToken token) =>
        runtime.Authority!.UpdateAuthorityAsync(instance.Value, (row, now) =>
            row.Owns(grant, now) && row.CanAdmitProtectedAttempt(operation, generation, ordinal), token);

    internal async Task WatchAsync(PhysicalDispatch entry, DurableCommandRuntime.StepCancellationScope step,
        CancellationToken token)
    {
        using var interval = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await interval.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var state = await runtime.Authority!.UpdateAuthorityAsync(instance.Value, (row, now) =>
                    (Live: row.ObserveActivity(entry, now), Owner: row.Owns(entry.Grant, now),
                     Graceful: row.Control == InstanceControl.Cancellation, row.Terminal, Current: row.IsCurrent(entry)),
                    token).ConfigureAwait(false);
                if (state.Current && state.Owner && state.Live && !state.Terminal) Pulse();
                if (!state.Owner || !state.Live || state.Terminal)
                    step.RequestOperatorCancellation(forced: state.Terminal || !state.Graceful);
                if (!state.Live) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // The body has returned when its supervision token is stopped. SqlClient
        // can report the interrupted observation as a database exception. The
        // independent return write and publication fence must still succeed.
        catch (System.Data.Common.DbException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (ordinary) Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("activity_uncertain");
            step.SignalActivity(error);
        }
    }

    internal async Task WithdrawUnenteredAsync(PhysicalDispatch entry, bool localVeto = false)
    {
        if (await runtime.Authority!.UpdateAuthorityAsync(instance.Value,
                (row, now) => row.WithdrawUnentered(entry, now, localVeto), CancellationToken.None).ConfigureAwait(false))
        {
            Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("unentered");
            runtime.ContinuationWake?.SignalResource();
        }
    }

    internal async Task ReturnedAsync(PhysicalDispatch entry)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                var recorded = await runtime.Authority!.UpdateAuthorityAsync(instance.Value,
                    (row, now) => (Ok: row.RecordReturn(entry, now), Wake: row.ReleaseEffect,
                        Overlap: row.Activity.GetValueOrDefault(entry.Id)?.OrdinaryExpired == true),
                    CancellationToken.None).ConfigureAwait(false);
                if (!recorded.Ok) throw new InvalidOperationException("Physical dispatch identity mismatch.");
                if (recorded.Wake is { NeedsWake: true }) runtime.ContinuationWake?.SignalResource();
                if (recorded.Overlap) Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("possible_overlap");
                return;
            }
            catch (Exception) when (i < 2)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopped.CancelAsync().ConfigureAwait(false);
        await renewal.ConfigureAwait(false);
        stopped.Dispose();
        if (Interlocked.Exchange(ref retired, 1) != 0) return;
        var released = false;
        var pendingResource = false;
        try
        {
            released = await runtime.Authority!.UpdateAuthorityAsync(instance.Value, (row, now) =>
            {
                // A local release may have signalled before this visit let go.
                pendingResource = row.DrivePending && row.OrdinaryWaits is not null;
                return row.Release(grant, now, Retry);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (interruptedRenewal && !released)
                Diagnostics.OrcaCoreDurableDiagnostics.RecordResource("owner_renewal_uncertain");
        }
        if (released && pendingResource) runtime.ContinuationWake?.SignalResource();
        if (released) pendingWake?.Signal();
    }
}
