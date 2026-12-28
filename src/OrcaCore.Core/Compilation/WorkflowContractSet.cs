using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Core.Definitions;

namespace OrcaCore.Core.Compilation;

internal sealed record WorkflowContractCandidate(
    Guid Id, int Version, string Fingerprint, WorkflowContractManifest Manifest)
{
    internal static WorkflowContractCandidate Create(
        Guid id, int version, string fingerprint, object definition) =>
        new(id, version, fingerprint, ((WorkflowDefinitionRuntimeMetadata)definition).Contracts);

    internal string Key => WorkflowContractSet.DefinitionKey(Id, Version);
    // The hosting policy is validated and stored atomically with the compiled definition.
    // It is separate from the portable wire contract used by callback-only readers.
    internal string? ProtectedExecution { get; init; }
    internal string? ProtectedPolicyDigest => ProtectedExecution is null ? null :
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(ProtectedExecution)));
    // Host bindings are scoped independently of the portable definition key.
    // Publish them in the same catalog transaction, before advertising the worker.
    internal IReadOnlyList<(string Key, string Canonical)> HostBindings { get; init; } = [];
    internal bool CanExecuteLocally { get; init; } = true;
    internal string Binding => "{\"plan\":\"" + Fingerprint + "\",\"digest\":\"" + Manifest.Digest +
        "\",\"manifest\":" + Manifest.Canonical +
        (ProtectedExecution is null ? "" : ",\"protectedExecution\":" + ProtectedExecution) + "}";
}

internal sealed record ContractMapping(string Name, int Version, Type? PayloadType, bool Writer)
{
    internal string Schema { get; } = WorkflowWireSchema.Describe(PayloadType);
}

internal sealed record ContractMismatch(int Index, string Fingerprint, string Path, string Existing, string Attempted)
{
    internal string Diagnostic => $"Contract mismatch at {Path}, existing {Existing}, requested {Attempted}.";
}

// One set per hosting boundary. Validate the complete local candidate and its durable
// bindings before publishing any mapping. A signal-only wait never creates a wire schema.
internal sealed class WorkflowContractSet
{
    private readonly object gate = new();
    private long revision;
    private readonly Dictionary<(string Key, bool Writer), ContractMapping> declared = [];
    internal long Revision { get { lock (gate) return revision; } }

    internal (long Revision, WorkflowContractCandidate[] Definitions, ContractMapping[] Mappings) Snapshot()
    {
        lock (gate) return (revision, definitions.Values.ToArray(), declared.Values.ToArray());
    }

    private readonly Dictionary<string, WorkflowContractCandidate> definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> schemas = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Key, bool Writer), Type?> mappings = [];
    internal Func<IReadOnlyList<(string Key, string Canonical)>, (int Index, string Existing)?>? Persist { get; init; }
    internal Func<string, string?>? Read { get; init; }

    internal static string DefinitionKey(Guid id, int version) =>
        string.Create(CultureInfo.InvariantCulture, $"definition/{id:N}/{version}");
    internal static string EventKey(string name, int version) =>
        string.Create(CultureInfo.InvariantCulture, $"event/{version}/{name}");

    internal static bool Same(object? left, object? right) =>
        ReferenceEquals(left, right) ||
        left is WorkflowContractManifest a && right is WorkflowContractManifest b &&
        a.Canonical == b.Canonical &&
        a.Values.Select(x => x.Type).SequenceEqual(b.Values.Select(x => x.Type)) &&
        a.Events.Select(x => x.PayloadType).SequenceEqual(b.Events.Select(x => x.PayloadType)) &&
        a.Subscriptions.Select(x => x.Family).SequenceEqual(b.Subscriptions.Select(x => x.Family));

    internal static void ReportMismatch(WorkflowContractManifest existing, object requested)
    {
        var attempted = Manifest(requested);
        var mismatch = new ContractMismatch(0, "", attempted.FirstDifference(existing) ?? "plan",
            existing.Digest, attempted.Digest);
        System.Diagnostics.Trace.TraceWarning(mismatch.Diagnostic);
    }

    internal static WorkflowContractManifest Manifest(object definition) =>
        ((WorkflowDefinitionRuntimeMetadata)definition).Contracts;

    // Staged installation re-enters registration under the registry gate. Once
    // the full batch is committed, publishing its handles must not issue more I/O.
    internal bool Contains(WorkflowContractCandidate candidate)
    {
        lock (gate)
            return definitions.TryGetValue(candidate.Key, out var old) &&
                old.Fingerprint == candidate.Fingerprint && old.ProtectedExecution == candidate.ProtectedExecution &&
                old.HostBindings.SequenceEqual(candidate.HostBindings) &&
                Same(old.Manifest, candidate.Manifest);
    }

    internal ContractMismatch? Bind(IReadOnlyList<WorkflowContractCandidate> batch,
        IReadOnlyList<ContractMapping>? explicitMappings = null)
    {
        lock (gate)
        {
            var rows = new List<(string Key, string Canonical)>();
            var origins = new List<(int Index, string Path)>();
            var proposed = new Dictionary<string, string>(StringComparer.Ordinal);
            var types = new Dictionary<(string Key, bool Writer), Type?>();
            var additions = new Dictionary<(string Key, bool Writer), ContractMapping>();
            var staged = new Dictionary<string, WorkflowContractCandidate>(StringComparer.Ordinal);

            ContractMismatch? Wire(string name, int version, string schema, Type? type, bool writer, int index, string path)
            {
                var key = EventKey(name, version);
                if (reservations.TryGetValue(key, out var pending) &&
                    (pending.Reader.Schema != schema || (!writer && pending.Reader.PayloadType != type)))
                    return Mismatch(index, path, pending.Reader.Schema, schema);
                if ((schemas.TryGetValue(key, out var prior) || proposed.TryGetValue(key, out prior)) && prior != schema)
                    return Mismatch(index, path, prior, schema);
                if ((mappings.TryGetValue((key, writer), out var local) || types.TryGetValue((key, writer), out local))
                    && type != local)
                    return Mismatch(index, path, prior ?? schema, schema);
                types[(key, writer)] = type;
                additions[(key, writer)] = new ContractMapping(name, version, type, writer);
                if (proposed.TryAdd(key, schema))
                {
                    rows.Add((key, schema));
                    origins.Add((index, path));
                }
                return null;
            }

            ContractMismatch Mismatch(int index, string path, string oldText, string newText) =>
                new(index, index < 0 ? "" : batch[index].Fingerprint, path, Hash(oldText), Hash(newText));

            foreach (var mapping in explicitMappings ?? [])
                if (Wire(mapping.Name, mapping.Version, mapping.Schema, mapping.PayloadType, mapping.Writer, -1,
                        EventKey(mapping.Name, mapping.Version)) is { } error)
                    return error;

            for (var i = 0; i < batch.Count; i++)
            {
                var candidate = batch[i];
                if ((definitions.TryGetValue(candidate.Key, out var old) || staged.TryGetValue(candidate.Key, out old))
                    && (candidate.Fingerprint != old.Fingerprint || candidate.ProtectedExecution != old.ProtectedExecution ||
                        !candidate.HostBindings.SequenceEqual(old.HostBindings) ||
                        !Same(candidate.Manifest, old.Manifest)))
                    return new(i, old.Fingerprint, candidate.Manifest.FirstDifference(old.Manifest) ?? "plan",
                        old.Manifest.Digest, candidate.Manifest.Digest);
                staged[candidate.Key] = candidate;
                foreach (var required in candidate.HostBindings)
                {
                    if (proposed.TryGetValue(required.Key, out var prior))
                    {
                        if (prior != required.Canonical) return Mismatch(i, required.Key, prior, required.Canonical);
                        continue;
                    }
                    proposed.Add(required.Key, required.Canonical);
                    rows.Add(required);
                    origins.Add((i, required.Key));
                }
                rows.Add((candidate.Key, candidate.Binding));
                origins.Add((i, "definition"));
                foreach (var evt in candidate.Manifest.Events)
                {
                    if (evt.SignalOnly) continue;
                    if (Wire(evt.Name, evt.Version, evt.Schema, evt.PayloadType, evt.IsWriter, i, evt.Path) is { } mismatch)
                        return mismatch;
                }
            }

            if (Persist?.Invoke(rows) is { } conflict)
            {
                var (index, path) = origins[conflict.Index];
                if (path != "definition")
                    return Mismatch(index, path, conflict.Existing, rows[conflict.Index].Canonical);
                using var document = JsonDocument.Parse(conflict.Existing);
                var previous = document.RootElement.GetProperty("manifest").GetRawText();
                var original = document.RootElement.GetProperty("plan").GetString()
                    ?? throw new InvalidDataException("Missing catalog fingerprint.");
                var current = batch[index].Manifest;
                return new(index, original, current.FirstDifference(previous) ?? "plan", Hash(previous), current.Digest);
            }
            foreach (var pair in proposed) schemas[pair.Key] = pair.Value;
            foreach (var pair in types) mappings[pair.Key] = pair.Value;
            foreach (var pair in staged) definitions[pair.Key] = pair.Value;
            foreach (var pair in additions) declared[pair.Key] = pair.Value;
            revision++;
            return null;
        }
    }

    // A reservation excludes an incompatible declaration during the append, but is
    // never visible to ingress. Concurrent waits for the same exact reader may proceed.
    private readonly Dictionary<string, (ContractMapping Reader, int Count)> reservations = new(StringComparer.Ordinal);

    internal sealed class WaitRegistration(WorkflowContractSet owner, string key, ContractMapping reader) : IDisposable
    {
        private bool finished;
        internal string Key => key;
        internal string Canonical => reader.Schema;
        // Move the reservation into a provisional instance's publication scope.
        // Disposal by the installing frame now leaves the reservation intact.
        internal WaitRegistration Transfer()
        {
            lock (owner.gate)
            {
                if (finished) throw new InvalidOperationException("Wait reservation already settled.");
                finished = true;
                return new WaitRegistration(owner, key, reader);
            }
        }

        internal void Commit() => Finish(true);
        public void Dispose() => Finish(false);
        private void Finish(bool commit)
        {
            lock (owner.gate)
            {
                if (finished) return;
                finished = true;
                var current = owner.reservations[key];
                if (commit)
                {
                    owner.schemas[key] = reader.Schema;
                    owner.mappings[(key, false)] = reader.PayloadType;
                    owner.declared[(key, false)] = reader;
                    owner.revision++;
                }
                if (current.Count == 1) owner.reservations.Remove(key);
                else owner.reservations[key] = (current.Reader, current.Count - 1);
            }
        }
    }

    internal WaitRegistration? PrepareWait(WorkflowEventContract contract, out ContractMismatch? failure)
    {
        failure = null;
        if (contract.BoundPayloadType is not { } type) return null;
        var name = contract.EventName.Value;
        var version = contract.Version.Value;
        if (Supports(name, version, type, false)) return null;

        var key = EventKey(name, version);
        var mapping = new ContractMapping(name, version, type, false);
        var stored = Read?.Invoke(key);
        lock (gate)
        {
            var prior = schemas.GetValueOrDefault(key) ?? stored;
            var reserved = reservations.TryGetValue(key, out var pending);
            if ((prior is not null && prior != mapping.Schema) ||
                (stored is not null && stored != mapping.Schema) ||
                (mappings.TryGetValue((key, false), out var local) && local != type) ||
                (reserved && pending.Reader.PayloadType != type))
            {
                failure = new(-1, "", key, Hash(prior ?? pending.Reader.Schema), Hash(mapping.Schema));
                return null;
            }
            reservations[key] = (mapping, checked(pending.Count + 1));
            return new WaitRegistration(this, key, mapping);
        }
    }

    internal bool TryGetReader(string name, int version, out Type? reader)
    {
        lock (gate)
            if (!mappings.TryGetValue((EventKey(name, version), false), out reader)) return false;
        return Supports(name, version, reader, writer: false);
    }

    // A callback need not load workflow code. The provider verifies incarnation on read.
    internal bool VerifyStored(Guid id, int version, string plan, string digest)
    {
        if (Read?.Invoke(DefinitionKey(id, version)) is not { } binding) return false;
        using var document = JsonDocument.Parse(binding);
        var root = document.RootElement;
        return root.GetProperty("plan").GetString() == plan && root.GetProperty("digest").GetString() == digest &&
            Hash(root.GetProperty("manifest").GetRawText()) == digest;
    }

    internal string Verify(Guid id, int version)
    {
        var key = DefinitionKey(id, version);
        WorkflowContractCandidate? binding;
        lock (gate) definitions.TryGetValue(key, out binding);
        if (binding is null || (Read is not null && Read(key) != binding.Binding))
            throw new InvalidDataException($"Missing or changed workflow contract {key}.");
        return binding.Manifest.Digest;
    }

    internal bool Supports(string name, int version, Type? type, bool writer)
    {
        var key = EventKey(name, version);
        string expected;
        lock (gate)
        {
            if (!mappings.TryGetValue((key, writer), out var found) || found != type)
                return false;
            expected = schemas[key];
        }
        if (Read is not null && Read(key) != expected)
            throw new InvalidDataException($"Missing or changed event contract {key}.");
        return true;
    }

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
