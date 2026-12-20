using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using OrcaCore.Internal;
using Ids = OrcaCore.Abstractions.Ids;

namespace OrcaCore;

/// <summary>Portable, value-free wire shapes. CLR identity belongs to the surrounding role binding.</summary>
internal static class WorkflowWireSchema
{
    private sealed record Schema(string Canonical, string Digest);

    private static readonly ConcurrentDictionary<Type, Schema> Cache = new();
    private static readonly Schema NoPayload = Build(null);

    // Stable protocol identifiers, independent of application class and assembly names.
    private static readonly Dictionary<Type, string> Scalars = new()
    {
        [typeof(bool)] = "bool", [typeof(char)] = "char16", [typeof(string)] = "string",
        [typeof(sbyte)] = "int8", [typeof(byte)] = "uint8", [typeof(short)] = "int16",
        [typeof(ushort)] = "uint16", [typeof(int)] = "int32", [typeof(uint)] = "uint32",
        [typeof(long)] = "int64", [typeof(ulong)] = "uint64", [typeof(decimal)] = "decimal128",
        [typeof(Int128)] = "int128", [typeof(UInt128)] = "uint128",
        [typeof(Half)] = "float16", [typeof(float)] = "float32", [typeof(double)] = "float64",
        [typeof(Guid)] = "uuid", [typeof(Uri)] = "uri", [typeof(byte[])] = "base64",
        [typeof(TimeSpan)] = "timespan", [typeof(DateTime)] = "date-time",
        [typeof(DateTimeOffset)] = "date-time-offset", [typeof(DateOnly)] = "date",
        [typeof(TimeOnly)] = "time", [typeof(JsonElement)] = "json", [typeof(Version)] = "version",
        [typeof(AuthoredLocation)] = "orca/location-v1", [typeof(FailureOccurrence)] = "orca/occurrence-v1",
        [typeof(WorkflowFailure)] = "orca/failure-v1", [typeof(DefinitionVersion)] = "orca/definition-version-v1",
        [typeof(DefinitionId)] = "orca/definition-id-v1", [typeof(InstanceId)] = "orca/instance-id-v1",
        [typeof(EventId)] = "orca/event-id-v1", [typeof(WaitId)] = "orca/wait-id-v1",
        [typeof(CorrelationId)] = "orca/correlation-id-v1", [typeof(Ids.CommandId)] = "orca/command-id-v1",
        [typeof(Ids.TimerId)] = "orca/timer-id-v1", [typeof(Ids.CausationId)] = "orca/causation-id-v1",
        [typeof(Ids.StreamVersion)] = "orca/stream-version-v1", [typeof(Ids.OutboxRecordId)] = "orca/outbox-id-v1",
        [typeof(EventName)] = "orca/event-name-v1", [typeof(AuthoredBranchId)] = "orca/branch-id-v1",
        [typeof(WorkflowOutcomeName)] = "orca/outcome-v1", [typeof(ResourcePoolName)] = "orca/resource-pool-v1",
        [typeof(TransientPoolName)] = "orca/transient-pool-v1", [typeof(StartIdempotencyKey)] = "orca/start-key-v1",
        [typeof(StopConfirmationId)] = "orca/stop-confirmation-v1", [typeof(ResourcePoolOperationId)] = "orca/pool-operation-v1",
        [typeof(ResourceGovernancePartitionId)] = "orca/partition-id-v1", [typeof(StepOperationId)] = "orca/step-operation-v1",
        [typeof(LeaseProtectionToken)] = "orca/lease-token-v1"
    };

    internal static string Describe(Type? type) => Get(type).Canonical;
    internal static string Digest(Type? type) => Get(type).Digest;
    internal static string Nominal(Type? type) => ResumedPayloadBinding.ForType(type);
    private static Schema Get(Type? type) => type is null ? NoPayload : Cache.GetOrAdd(type, static t => Build(t));

    private static Schema Build(Type? type)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("format", 1);
            json.WriteString("codec", FixedWorkflowValueCodec.Format);
            json.WritePropertyName("type");
            if (type is null) json.WriteNullValue();
            else WriteShape(json, type, FixedWorkflowValueCodec.SchemaOptions(type), []);
            json.WriteEndObject();
        }
        return new Schema(Encoding.UTF8.GetString(buffer.WrittenSpan),
            Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan)));
    }

    private static void WriteShape(Utf8JsonWriter json, Type declared, JsonSerializerOptions options,
        Dictionary<Type, int> ancestors)
    {
        var type = Nullable.GetUnderlyingType(declared) ?? declared;
        json.WriteStartObject();
        if (ancestors.TryGetValue(type, out var depth))
        {
            // A finite tree may have a recursive declaration. The codec still rejects cyclic values.
            json.WriteNumber("reference", depth);
            json.WriteBoolean("nullable", declared != type || !type.IsValueType);
            json.WriteEndObject();
            return;
        }

        ancestors.Add(type, ancestors.Count);
        var info = options.GetTypeInfo(type);
        var kind = Scalars.TryGetValue(type, out var scalar) ? scalar : type.IsEnum ? "enum" : info.Kind switch
        {
            JsonTypeInfoKind.Object => "object",
            JsonTypeInfoKind.Dictionary => "map",
            JsonTypeInfoKind.Enumerable => "array",
            _ => throw new NotSupportedException("The fixed codec has no portable schema for this contract.")
        };
        json.WriteString("kind", kind);
        json.WriteBoolean("nullable", declared != type || !type.IsValueType);
        if (type.IsEnum)
        {
            json.WriteString("storage", Scalars[type.GetEnumUnderlyingType()]);
            json.WriteStartObject("values");
            foreach (var name in type.GetEnumNames().Order(StringComparer.Ordinal))
                json.WriteString(name, Enum.Format(type, Enum.Parse(type, name), "D"));
            json.WriteEndObject();
        }
        else if (kind == "object")
        {
            if ((type.IsAbstract || type.IsInterface) && info.PolymorphismOptions is null)
                throw new NotSupportedException("An abstract contract requires an explicit discriminator mapping.");
            json.WriteNumber("numbers", (int)(info.NumberHandling ?? JsonNumberHandling.Strict));
            json.WriteStartArray("members");
            foreach (var property in info.Properties.OrderBy(property => property.Order))
            {
                if (property.Get is null) continue;
                if (property.IsExtensionData)
                    throw new NotSupportedException("Extension data is outside the fixed workflow contract.");
                json.WriteStartObject();
                json.WriteString("name", property.Name);
                json.WriteBoolean("required", property.IsRequired);
                json.WriteNumber("numbers", (int)(property.NumberHandling ?? info.NumberHandling ?? JsonNumberHandling.Strict));
                json.WriteNumber("ignore", (int)IgnoreCondition(property));
                json.WritePropertyName("type");
                WriteShape(json, property.PropertyType, options, ancestors);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            if (info.PolymorphismOptions is { } polymorphism)
            {
                json.WriteString("discriminator", polymorphism.TypeDiscriminatorPropertyName);
                json.WriteStartArray("cases");
                foreach (var derived in polymorphism.DerivedTypes.OrderBy(
                             item => Discriminator(item.TypeDiscriminator), StringComparer.Ordinal))
                {
                    json.WriteStartObject();
                    json.WriteString("tag", Discriminator(derived.TypeDiscriminator));
                    json.WritePropertyName("type");
                    WriteShape(json, derived.DerivedType, options, ancestors);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
        }
        else if (kind is "array" or "map")
        {
            if (info.KeyType is { } key)
            {
                json.WritePropertyName("key");
                WriteShape(json, key, options, ancestors);
            }
            json.WritePropertyName("element");
            WriteShape(json, info.ElementType ?? throw new NotSupportedException("Missing collection element contract."),
                options, ancestors);
        }
        ancestors.Remove(type);
        json.WriteEndObject();
    }

    private static JsonIgnoreCondition IgnoreCondition(JsonPropertyInfo property)
    {
        if (property.ShouldSerialize is null) return JsonIgnoreCondition.Never;
        var attributes = property.AttributeProvider?.GetCustomAttributes(typeof(JsonIgnoreAttribute), false);
        return attributes?.OfType<JsonIgnoreAttribute>().SingleOrDefault()?.Condition ?? JsonIgnoreCondition.Never;
    }

    private static string Discriminator(object? value) => value switch
    {
        string text => "s:" + text,
        int number => "i:" + number.ToString(CultureInfo.InvariantCulture),
        _ => throw new NotSupportedException("Workflow polymorphism requires an explicit string or integer discriminator.")
    };
}
