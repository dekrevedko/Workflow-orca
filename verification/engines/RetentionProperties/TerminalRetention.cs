using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Ephemeral.Execution;

namespace OrcaCore.Verification.RetentionProperties;

internal static class TerminalRetention
{
    internal static string? Check(RetentionTrace trace, bool negativeControl)
    {
        var clock = new ManualClock();
        using var coordinator = new EphemeralRetentionCoordinator(clock,
            new(trace.Capacity, TimeSpan.FromTicks(trace.MaxAge), TimeSpan.FromTicks(1)));
        var executions = new List<Lifetime>();
        var settlementOrder = new List<Lifetime>();
        var retired = new HashSet<int>();
        var actualCleanup = new List<int>();

        int Admit(Protection protection)
        {
            var id = executions.Count;
            var lifetime = new EphemeralInstanceLifetime(InstanceId.Parse(Guid.NewGuid().ToString()));
            lifetime.Initialize(() => actualCleanup.Add(id), null, coordinator);
            if (!lifetime.TryAccept(CancellationToken.None))
                throw new InvalidOperationException("Could not accept a generated instance.");
            IDisposable? lease = null;
            if (protection == Protection.Pin)
            {
                if (!lifetime.TryPin(out var pin))
                    throw new InvalidOperationException("Could not pin a generated instance.");
                lease = pin;
            }
            else if (protection == Protection.PhysicalWork)
                lease = lifetime.Own();

            var entry = new Lifetime(id, lifetime, protection, lease);
            executions.Add(entry);
            if (protection != Protection.PhysicalWork)
            {
                entry.SettledAt = clock.Ticks;
                settlementOrder.Add(entry);
            }
            lifetime.SignalTerminal();
            return id;
        }

        void Release(int id)
        {
            var entry = executions[id];
            if (entry.Protection == Protection.PhysicalWork)
            {
                entry.SettledAt = clock.Ticks;
                settlementOrder.Add(entry);
            }
            entry.Protection = Protection.None;
            entry.Lease!.Dispose();
        }

        string? Compare(string action)
        {
            var eligible = settlementOrder.Where(entry => entry.Protection == Protection.None && !retired.Contains(entry.Id))
                .ToArray();
            var young = eligible.Where(entry => clock.Ticks - entry.SettledAt < trace.MaxAge).ToArray();
            var retained = young.TakeLast(trace.Capacity).ToHashSet();
            var expectedCleanup = eligible.Where(entry => !retained.Contains(entry)).Select(entry => entry.Id).ToArray();
            retired.UnionWith(expectedCleanup);

            if (!actualCleanup.SequenceEqual(expectedCleanup))
                return $"{action}: expected cleanup [{string.Join(", ", expectedCleanup)}], observed [{string.Join(", ", actualCleanup)}]";
            actualCleanup.Clear();
            if (coordinator.TrackedCount != executions.Count - retired.Count ||
                executions.Any(entry => entry.Instance.IsRetired != retired.Contains(entry.Id)))
                return $"{action}: tracked or retired instances differ from the model";
            if (executions.Any(entry => !retired.Contains(entry.Id) &&
                entry.Instance.IsPhysicallySettled != settlementOrder.Contains(entry)))
                return $"{action}: physical settlement differs from the model";
            return null;
        }

        var pinned = Admit(Protection.Pin);
        var working = Admit(Protection.PhysicalWork);
        for (var index = 0; index <= trace.Capacity; index++)
        {
            Admit(Protection.None);
            if (Compare($"same-tick admission {index + 1}") is { } mismatch)
                return mismatch;
        }

        clock.Ticks = trace.MaxAge - 1;
        clock.Sweep();
        if (Compare("sweep one tick before expiry") is { } earlyMismatch)
            return earlyMismatch;

        clock.Ticks = trace.MaxAge;
        if (negativeControl)
            clock.Ticks--;
        clock.Sweep();
        clock.Ticks = trace.MaxAge;
        if (Compare("sweep at expiry") is { } ageMismatch)
            return ageMismatch;

        Release(pinned);
        if (Compare("release expired pin") is { } pinMismatch)
            return pinMismatch;
        Release(working);
        if (Compare("settle terminal physical work") is { } workMismatch)
            return workMismatch;

        var protectedIds = new List<int>();
        foreach (var admission in trace.Additional)
        {
            clock.Ticks += admission.Advance;
            clock.Sweep();
            if (Compare("sweep before generated admission") is { } sweepMismatch)
                return sweepMismatch;
            var id = Admit(admission.Protection);
            if (admission.Protection != Protection.None)
                protectedIds.Add(id);
            if (Compare($"generated admission {id}") is { } admissionMismatch)
                return admissionMismatch;
        }

        protectedIds.Reverse();
        foreach (var id in protectedIds)
        {
            Release(id);
            if (Compare($"release protection {id}") is { } releaseMismatch)
                return releaseMismatch;
        }
        clock.Ticks += trace.MaxAge;
        clock.Sweep();
        return Compare("final idle sweep");
    }

    private sealed class Lifetime(int id, EphemeralInstanceLifetime instance, Protection protection, IDisposable? lease)
    {
        internal int Id { get; } = id;
        internal EphemeralInstanceLifetime Instance { get; } = instance;
        internal Protection Protection { get; set; } = protection;
        internal IDisposable? Lease { get; } = lease;
        internal long SettledAt { get; set; }
    }

    private sealed class ManualClock : TimeProvider
    {
        private Action? callback;
        internal long Ticks { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;

        public override ITimer CreateTimer(TimerCallback handler, object? state, TimeSpan dueTime, TimeSpan period)
        {
            callback = () => handler(state);
            return new ManualTimer();
        }

        internal void Sweep() => callback!();

        private sealed class ManualTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
