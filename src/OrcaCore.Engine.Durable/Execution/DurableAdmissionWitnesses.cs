using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Engine.Durable.Execution;

// A host-local admission acknowledgement, never persisted and never an ownership fence.
// A pending handle is reserved BEFORE native IO; only its original successful ack
// can promote it. Retirement cannot be undone by a delayed ack into an empty map.
internal sealed class DurableAdmissionWitnesses
{
    internal readonly record struct Coordinate(InstanceId Instance, string Fiber, string Identity);
    internal enum Observation { Missing, Ready, Busy }
    internal enum Phase { Pending, Ready, Claimed, Entered, Retired }
    private readonly object sync = new();
    private readonly Dictionary<(InstanceId Instance, string Fiber), Slot> slots = [];
    internal sealed class Slot(Coordinate coordinate, long expectedW)
    {
        internal readonly Coordinate Coordinate = coordinate;
        internal readonly long ExpectedW = expectedW;
        internal long AcknowledgedW;
        internal Phase Phase = Phase.Pending;
    }
    internal sealed class Admission : IDisposable
    {
        private readonly DurableAdmissionWitnesses owner;
        private readonly Slot slot;
        internal Admission(DurableAdmissionWitnesses owner, Slot slot) { this.owner = owner; this.slot = slot; }
        internal void Acknowledge(StreamVersion version)
        {
            lock (owner.sync)
            {
                if (owner.Installed(slot) && slot.Phase == Phase.Pending && version.Value > slot.ExpectedW)
                { slot.AcknowledgedW = version.Value; slot.Phase = Phase.Ready; }
            }
        }
        public void Dispose()
        {
            lock (owner.sync)
                if (slot.Phase == Phase.Pending) owner.Retire(slot);
        }
    }
    internal sealed class Claim(DurableAdmissionWitnesses owner, Slot slot) : IDisposable
    {
        internal bool IsCurrent { get { lock (owner.sync) return !returned && owner.Installed(slot) && slot.Phase == Phase.Claimed; } }
        internal bool AuthorizeEntry()
        {
            lock (owner.sync)
            {
                if (returned || !owner.Installed(slot) || slot.Phase != Phase.Claimed) return false;
                slot.Phase = Phase.Entered; return true;
            }
        }
        // Only an unconsumed local witness can return to Ready on a stopped
        // preparation. A completed authorization can never be undone here.
        private bool returned;
        internal void ReturnBeforeEntry()
        {
            lock (owner.sync)
                if (!returned && owner.Installed(slot) && slot.Phase == Phase.Claimed)
                {
                    returned = true;
                    slot.Phase = Phase.Ready;
                }
        }
        public void Dispose()
        {
            lock (owner.sync)
                if (!returned) owner.Retire(slot);
        }
    }
    internal Admission? Begin(Coordinate coordinate, StreamVersion expectedW)
    {
        lock (sync)
        {
            var key = (coordinate.Instance, coordinate.Fiber);
            if (slots.TryGetValue(key, out var previous))
            {
                // Equal-base duplicates never submit/abort the original owner's admission.
                // New policy ordinals may replace only an older coordinate after its result.
                if (expectedW.Value <= previous.ExpectedW || coordinate == previous.Coordinate ||
                    expectedW.Value < previous.AcknowledgedW) return null;
                Retire(previous);
            }
            var slot = new Slot(coordinate, expectedW.Value); slots.Add(key, slot);
            return new Admission(this, slot);
        }
    }
    // Certification observes a returned snapshot, outside both this lock and command IO.
    internal Action<Coordinate, StreamVersion, Observation>? AfterInspect { get; set; }
    internal Observation Inspect(Coordinate coordinate, StreamVersion observedW)
    {
        Observation observed;
        lock (sync) observed = InspectCore(coordinate, observedW);
        AfterInspect?.Invoke(coordinate, observedW, observed);
        return observed;
    }
    private Observation InspectCore(Coordinate coordinate, StreamVersion observedW)
    {
        if (!slots.TryGetValue((coordinate.Instance, coordinate.Fiber), out var slot)) return Observation.Missing;
        if (slot.Phase == Phase.Pending)
        {
            // A pre-commit observer must not steal the outstanding pending owner.
            if (observedW.Value <= slot.ExpectedW || coordinate == slot.Coordinate) return Observation.Busy;
            Retire(slot); return Observation.Missing;
        }
        if (observedW.Value < slot.AcknowledgedW) return Observation.Missing;
        if (coordinate != slot.Coordinate) { Retire(slot); return Observation.Missing; }
        return slot.Phase == Phase.Ready ? Observation.Ready : Observation.Busy;
    }
    internal Observation TryClaim(Coordinate coordinate, StreamVersion observedW, bool ambiguous, out Claim? claim)
    {
        lock (sync)
        {
            claim = null; var observed = InspectCore(coordinate, observedW);
            if (observed == Observation.Busy || observed == Observation.Missing && !ambiguous) return observed;
            var key = (coordinate.Instance, coordinate.Fiber);
            if (observed == Observation.Missing && slots.ContainsKey(key)) return Observation.Busy;
            if (!slots.TryGetValue(key, out var slot))
            {
                // This local claim serializes already-ambiguous recovery; it grants no clean authority.
                slot = new Slot(coordinate, observedW.Value) { AcknowledgedW = observedW.Value };
                slots.Add(key, slot);
            }
            slot.Phase = Phase.Claimed; claim = new Claim(this, slot); return Observation.Ready;
        }
    }
    internal void ObserveTerminal(InstanceId instance)
    {
        lock (sync)
            foreach (var slot in slots.Where(row => row.Key.Instance.Equals(instance)).Select(row => row.Value).ToArray()) Retire(slot);
    }
    internal int Count { get { lock (sync) return slots.Count; } }
    private bool Installed(Slot slot) => slots.TryGetValue((slot.Coordinate.Instance, slot.Coordinate.Fiber), out var current) && ReferenceEquals(current, slot);
    private void Retire(Slot slot)
    {
        slot.Phase = Phase.Retired;
        if (Installed(slot)) slots.Remove((slot.Coordinate.Instance, slot.Coordinate.Fiber));
    }
}
