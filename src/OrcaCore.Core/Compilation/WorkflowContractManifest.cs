using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OrcaCore.Core.Compilation;

internal sealed record WorkflowValueBinding(string Path, Type? Type);

internal sealed record WorkflowEventBinding(
    string Name, int Version, Type? PayloadType, bool IsWriter, string Path)
{
    internal bool SignalOnly => !IsWriter && PayloadType is null;
    internal string Schema => WorkflowWireSchema.Describe(PayloadType);
    internal string Digest => WorkflowWireSchema.Digest(PayloadType);
}

/// <summary>
/// A canonical contract is independent of the plan fingerprint. Never reconstruct Types
/// from persisted documents. Local registration additionally compares live Type objects.
/// </summary>
internal sealed class WorkflowContractManifest
{
    internal string Canonical { get; }
    internal string Digest { get; }
    internal IReadOnlyList<WorkflowValueBinding> Values { get; }
    internal IReadOnlyList<WorkflowEventBinding> Events { get; }
    internal IReadOnlyList<CompiledSubscription> Subscriptions { get; }

    internal WorkflowContractManifest(
        WorkflowExecutionMode mode,
        IEnumerable<WorkflowValueBinding> values,
        IEnumerable<WorkflowEventBinding> events,
        IEnumerable<CompiledSubscription>? subscriptions = null)
    {
        Values = Array.AsReadOnly(values.ToArray());
        Events = Array.AsReadOnly(events.ToArray());
        Subscriptions = Array.AsReadOnly((subscriptions ?? []).ToArray());
        var bytes = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            writer.WriteNumber("format", 1);
            writer.WriteString("codec", CompiledWorkflowPlan.CodecFormat);
            writer.WriteString("mode", mode == WorkflowExecutionMode.Durable ? "durable" : "ephemeral");
            writer.WriteStartArray("values");
            foreach (var value in Values)
            {
                writer.WriteStartObject();
                WriteText(writer, "path", value.Path);
                WriteBinding(writer, value.Type);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("events");
            foreach (var binding in Events)
            {
                writer.WriteStartObject();
                WriteText(writer, "path", binding.Path);
                WriteText(writer, "name", binding.Name);
                writer.WriteNumber("version", binding.Version);
                writer.WriteBoolean("writer", binding.IsWriter);
                writer.WriteBoolean("signalOnly", binding.SignalOnly);
                WriteBinding(writer, binding.PayloadType);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("subscriptions");
            foreach (var declaration in Subscriptions)
            {
                writer.WriteStartObject();
                WriteText(writer, "name", declaration.Name.Value);
                writer.WriteString("family", WorkflowWireSchema.Nominal(declaration.Family));
                writer.WriteString("digest", declaration.BindingDigest);
                writer.WriteBoolean("filtered", declaration.Selector is not null);
                writer.WriteStartArray("members");
                foreach (var member in declaration.Contracts)
                {
                    writer.WriteStartObject();
                    WriteText(writer, "name", member.EventName.Value);
                    writer.WriteNumber("version", member.Version.Value);
                    WriteBinding(writer, member.BoundPayloadType);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        Canonical = Encoding.UTF8.GetString(bytes.WrittenSpan);
        Digest = Convert.ToHexStringLower(SHA256.HashData(bytes.WrittenSpan));
    }

    private static void WriteBinding(Utf8JsonWriter writer, Type? type)
    {
        if (type is null)
        {
            writer.WriteNull("nominal");
            writer.WriteNull("schema");
            return;
        }
        writer.WriteString("nominal", WorkflowWireSchema.Nominal(type));
        writer.WritePropertyName("schema");
        writer.WriteRawValue(WorkflowWireSchema.Describe(type), skipInputValidation: true);
    }

    // JsonWriter normalizes unmatched surrogates. Preserve every author-supplied
    // UTF-16 code unit in identities, just as the structural fingerprint does.
    private static void WriteText(Utf8JsonWriter writer, string key, string text)
    {
        if (global::OrcaCore.Internal.FixedWorkflowValueCodec.IsWellFormedUtf16(text))
        {
            writer.WriteString(key, text);
            return;
        }
        var escaped = new StringBuilder("\"");
        foreach (var unit in text)
            escaped.Append("\\u").Append(((int)unit).ToString("X4", CultureInfo.InvariantCulture));
        writer.WritePropertyName(key);
        writer.WriteRawValue(escaped.Append('"').ToString(), skipInputValidation: true);
    }

    internal string? FirstDifference(WorkflowContractManifest other)
    {
        if (FirstDifference(other.Canonical) is { } path) return path;
        for (var i = 0; i < Values.Count; i++)
            if (Values[i].Type != other.Values[i].Type) return Values[i].Path;
        for (var i = 0; i < Subscriptions.Count; i++)
            if (Subscriptions[i].Family != other.Subscriptions[i].Family) return $"subscriptions/{i}";
        for (var i = 0; i < Events.Count; i++)
            if (Events[i].PayloadType != other.Events[i].PayloadType) return Events[i].Path;
        return null;
    }

    internal string? FirstDifference(string canonical)
    {
        if (Canonical == canonical) return null;
        // Parse only to diagnose a conflict. Never trust paths or executable type
        // names from storage. Any unreviewed document form remains a conflict.
        try
        {
            using var own = JsonDocument.Parse(Canonical);
            using var other = JsonDocument.Parse(canonical);
            foreach (var field in new[] { "format", "codec", "mode" })
                if (!other.RootElement.TryGetProperty(field, out var value) ||
                    value.GetRawText() != own.RootElement.GetProperty(field).GetRawText()) return field;
            foreach (var group in new[] { "values", "events", "subscriptions" })
            {
                var rows = own.RootElement.GetProperty(group);
                if (!other.RootElement.TryGetProperty(group, out var old)) return group;
                for (var index = 0; index < rows.GetArrayLength(); index++)
                    if (index >= old.GetArrayLength() || rows[index].GetRawText() != old[index].GetRawText())
                        return group switch
                        {
                            "values" => Values[index].Path,
                            "events" => Events[index].Path,
                            _ => $"subscriptions/{index}"
                        };
                if (old.GetArrayLength() != rows.GetArrayLength()) return group;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return "format";
        }
        return "manifest";
    }
}
