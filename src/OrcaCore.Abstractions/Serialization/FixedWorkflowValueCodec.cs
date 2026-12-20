using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

#if ORCACORE_CORE_CODEC_COPY
namespace OrcaCore.Core.Internal;
#else
namespace OrcaCore.Internal;
#endif

/// <summary>
/// Implements the one fixed codec used for workflow values in every engine.
/// </summary>
internal static class FixedWorkflowValueCodec
{
    private static readonly ConcurrentDictionary<Type, bool> DeclaredTypeSupport = new();
    private static JsonSerializerOptions? serializerOptions;

    private static JsonSerializerOptions SerializerOptions
    {
        [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Unconfigured legacy JIT serializer metadata only.")]
        get => LazyInitializer.EnsureInitialized(ref serializerOptions, CreateSerializerOptions);
    }

    internal const string Format = "orcacore-json-v1";

    internal const int MaxEncodedValueBytes = 256 * 1024;

    internal static bool IsSupportedDeclaredType(Type declaredType)
    {
        try
        {
            if (!IsSupportedDeclaredShape(declaredType)) return false;
            _ = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.ResolveContract(declaredType);
        }
        catch (global::OrcaCore.Internal.WorkflowJsonContractException) { return false; }
        return true;
    }

    internal static bool IsSupportedDeclaredShape(Type declaredType)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        if (global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal() is { } generated)
            return DeclaredTypeSupport.GetOrAdd(declaredType, type => IsSupportedGeneratedShape(type, generated, []));
        if (!global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled ||
            !global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.LegacyReflectionEnabled)
            throw new InvalidOperationException("Reflection workflow metadata is unavailable.");
        return DeclaredTypeSupport.GetOrAdd(declaredType, static type => IsSupportedDeclaredType(type, []));
    }

    internal static byte[] Serialize(object? value, Type declaredType)
        => Serialize(value, declaredType, out _);

    internal static byte[] Serialize(object? value, Type declaredType, out object? detached,
        Action<int>? checkEncodedLength = null)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        EnsureSupportedDeclaredType(declaredType);
        if (value is null && declaredType.IsValueType && Nullable.GetUnderlyingType(declaredType) is null)
            throw new NotSupportedException($"Null cannot round-trip through '{declaredType}' with {Format}.");

        var bytes = Write(value, declaredType);
        checkEncodedLength?.Invoke(bytes.Length);
        // Values with a fixed, immutable integral representation are already detached.
        if (value is null or bool or byte or sbyte or short or ushort or int or uint or long or ulong or Guid)
        {
            detached = value;
            return bytes;
        }

        try
        {
            detached = ReadVerified(bytes, declaredType);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
        {
            throw new NotSupportedException($"A value of '{declaredType}' does not round-trip losslessly through {Format}.", error);
        }
        return bytes;
    }

    private static byte[] Write(object? value, Type declaredType)
    {
        ValidateGraph(value, declaredType, new HashSet<object>(ReferenceEqualityComparer.Instance));
        var options = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal();
        if (options is not null) return JsonSerializer.SerializeToUtf8Bytes(value, options.GetTypeInfo(declaredType));
        if (!global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled ||
            !global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.LegacyReflectionEnabled)
            throw new InvalidOperationException("Reflection workflow metadata is unavailable.");
        return JsonSerializer.SerializeToUtf8Bytes(value, declaredType, SerializerOptions);
    }

    internal static object? Deserialize(ReadOnlySpan<byte> payload, Type declaredType)
    {
        ArgumentNullException.ThrowIfNull(declaredType);
        EnsureSupportedDeclaredType(declaredType);
        return ReadVerified(payload, declaredType);
    }

    // Verify the very object that will be returned to the caller. A second decode
    // could invoke a different application constructor or setter.
    private static object? ReadVerified(ReadOnlySpan<byte> payload, Type declaredType)
    {
        var result = Read(payload, declaredType);
        if (!payload.SequenceEqual(Write(result, declaredType)))
            throw new InvalidDataException($"The stored representation of '{declaredType}' does not round-trip through {Format}.");
        return result;
    }

    private static object? Read(ReadOnlySpan<byte> payload, Type declaredType)
    {
        var options = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal();
        if (options is not null) return JsonSerializer.Deserialize(payload, options.GetTypeInfo(declaredType));
        if (!global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled ||
            !global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.LegacyReflectionEnabled)
            throw new InvalidOperationException("Reflection workflow metadata is unavailable.");
        return JsonSerializer.Deserialize(payload, declaredType, SerializerOptions);
    }

    private static void EnsureSupportedDeclaredType(Type declaredType)
    {
        if (!IsSupportedDeclaredShape(declaredType))
        {
            throw new NotSupportedException(
                $"Declared payload type '{declaredType.FullName}' uses serialization customization " +
                $"that is not supported by {Format}.");
        }
        _ = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.ResolveContract(declaredType);
    }

    // Contract identity uses the same resolver and converter list as the actual value codec.
    internal static JsonSerializerOptions SchemaOptions(Type declaredType)
    {
        EnsureSupportedDeclaredType(declaredType);
        if (global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal() is { } generated)
            return generated;
        if (!global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled ||
            !global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.LegacyReflectionEnabled)
            throw new InvalidOperationException("Reflection workflow metadata is unavailable.");
        return SerializerOptions;
    }

    private static bool IsSupportedGeneratedShape(Type type, JsonSerializerOptions options, HashSet<Type> active)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsPointer || type.IsByRef || type.IsByRefLike || type.ContainsGenericParameters ||
            typeof(Delegate).IsAssignableFrom(type)) return false;
        if (!active.Add(type)) return true;
        try
        {
            if (!HasOnlyProductOwnedConverter(type, type)) return false;
            if (TryGetDictionaryTypes(type, out var key, out var value))
                return key == typeof(string) && IsSupportedGeneratedShape(value, options, active);
            if (TryGetSequenceElementType(type, out var element))
                return IsSupportedGeneratedShape(element, options, active);
            if (IsCollectionLike(type)) return false;
            if (IsLeafType(type) || type == typeof(global::OrcaCore.WorkflowFailure) ||
                type == typeof(global::OrcaCore.FailureOccurrence) || type == typeof(global::OrcaCore.AuthoredLocation)) return true;
            // Tuple fields are absent even from generated JSON member lists.
            if (type.IsValueType && type.IsGenericType && typeof(System.Runtime.CompilerServices.ITuple).IsAssignableFrom(type))
                throw OmittedField(type, "Item1");
            // A trimmed JIT can generate code even when reflection metadata
            // has been removed. Only inspect fields when both features exist.
            if (JsonSerializer.IsReflectionEnabledByDefault &&
                global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled)
                _ = DeclaredJsonMembers(type);
            System.Text.Json.Serialization.Metadata.JsonTypeInfo info;
            try { info = options.GetTypeInfo(type); }
            catch (NotSupportedException) { return true; } // ResolveContract supplies SFE-TYPE-003; never discover missing members.
            if (info.PolymorphismOptions is { } polymorphism)
                foreach (var derived in polymorphism.DerivedTypes)
                    if (!IsSupportedGeneratedShape(derived.DerivedType, options, active)) return false;
            foreach (var property in info.Properties)
            {
                // Like the legacy serialized-member walk, exclude write-only members.
                if (property.Get is null) continue;
                if (property.AttributeProvider?.GetCustomAttributes(typeof(JsonConverterAttribute), inherit: false).Length > 0 &&
                    type.Assembly != typeof(global::OrcaCore.DefinitionId).Assembly) return false;
                if (!IsSupportedGeneratedShape(property.PropertyType, options, active)) return false;
            }
            return true;
        }
        finally { active.Remove(type); }
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Unconfigured legacy JIT declared-shape discovery only.")]
    private static bool IsSupportedDeclaredType(Type declaredType, HashSet<Type> activeTypes)
    {
        declaredType = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        if (declaredType == typeof(global::OrcaCore.WorkflowFailure) ||
            declaredType == typeof(global::OrcaCore.FailureOccurrence) ||
            declaredType == typeof(global::OrcaCore.AuthoredLocation))
        {
            return true;
        }

        if (declaredType.IsPointer ||
            declaredType.IsByRef ||
            declaredType.IsByRefLike ||
            declaredType.ContainsGenericParameters ||
            typeof(Delegate).IsAssignableFrom(declaredType))
        {
            return false;
        }

        if (!activeTypes.Add(declaredType))
        {
            return true;
        }

        try
        {
            if (!HasOnlyProductOwnedConverter(declaredType, declaredType))
            {
                return false;
            }

            if (TryGetDictionaryTypes(declaredType, out var keyType, out var valueType))
            {
                return keyType == typeof(string) &&
                       IsSupportedDeclaredType(valueType, activeTypes);
            }

            if (TryGetSequenceElementType(declaredType, out var elementType))
            {
                return IsSupportedDeclaredType(elementType, activeTypes);
            }

            if (IsCollectionLike(declaredType))
            {
                return false;
            }

            if (IsLeafType(declaredType))
            {
                return true;
            }

            var members = DeclaredJsonMembers(declaredType);
            foreach (var derivedType in declaredType
                         .GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false)
                         .Select(attribute => attribute.DerivedType))
            {
                if (!IsSupportedDeclaredType(derivedType, activeTypes))
                {
                    return false;
                }
            }

            foreach (var (member, memberType) in members)
            {
                if (!HasOnlyProductOwnedConverter(member, declaredType) ||
                    !IsSupportedDeclaredType(memberType, activeTypes))
                {
                    return false;
                }
            }

            return true;
        }
        finally
        {
            activeTypes.Remove(declaredType);
        }
    }

    // Compare the declared contract before serialization. Byte replay cannot
    // expose a member lost on both writes. Walk each level for private includes
    // and hidden members, collapsing only real overrides (including ignored ones).
    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("JIT workflow member discovery needs untrimmed member metadata.")]
    private static List<(MemberInfo Member, Type Type)> DeclaredJsonMembers(Type type)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var members = new List<(MemberInfo, Type)>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var getters = new HashSet<MethodInfo>();
        for (var owner = type; owner is not null && owner != typeof(object); owner = owner.BaseType)
        {
            foreach (var property in owner.GetProperties(flags))
            {
                if (property.GetMethod is { IsVirtual: true } getter && !getters.Add(getter.GetBaseDefinition()))
                    continue;
                if (IsSerializedProperty(property)) Add(property, property.PropertyType);
            }

            foreach (var field in owner.GetFields(flags))
            {
                if (field.GetCustomAttribute<JsonIgnoreAttribute>(inherit: false)?.Condition == JsonIgnoreCondition.Always)
                    continue;
                if (field.IsDefined(typeof(JsonIncludeAttribute), inherit: false))
                    Add(field, field.FieldType);
                else if (field.IsPublic)
                    throw OmittedField(owner, field.Name);
            }
        }

        return members;

        void Add(MemberInfo member, Type memberType)
        {
            var name = member.GetCustomAttribute<JsonPropertyNameAttribute>(inherit: false)?.Name ?? member.Name;
            if (!names.Add(name))
                throw new global::OrcaCore.Internal.WorkflowJsonContractException("SFE-TYPE-002",
                    $"Members of '{type.FullName}' share JSON name '{name}'. Assign distinct names with [JsonPropertyName].");
            members.Add((member, memberType));
        }
    }

    private static global::OrcaCore.Internal.WorkflowJsonContractException OmittedField(Type type, string member) =>
        new("SFE-TYPE-002", $"Public field '{type.FullName}.{member}' is omitted by {Format}. Use a property or [JsonInclude].");

    private static bool HasOnlyProductOwnedConverter(MemberInfo member, Type owningType)
    {
        var converter = member.GetCustomAttribute<JsonConverterAttribute>(inherit: false);
        if (converter is null)
        {
            return true;
        }

        var productAssembly = typeof(global::OrcaCore.DefinitionId).Assembly;
        return owningType.Assembly == productAssembly &&
               converter.ConverterType?.Assembly == productAssembly;
    }

    private static bool IsSerializedProperty(PropertyInfo property)
    {
        if (property.GetIndexParameters().Length != 0 ||
            property.GetCustomAttribute<JsonIgnoreAttribute>(inherit: false)?.Condition ==
            JsonIgnoreCondition.Always)
        {
            return false;
        }

        return property.GetMethod?.IsPublic == true ||
               property.GetCustomAttribute<JsonIncludeAttribute>(inherit: false) is not null;
    }

    // Preserve ordinal identity when values cross a UTF-8 storage or JSON boundary.
    internal static bool IsWellFormedUtf16(ReadOnlySpan<char> text)
    {
        while (true)
        {
            var i = text.IndexOfAnyInRange('\uD800', '\uDFFF');
            if (i < 0) return true;
            if (i + 1 >= text.Length || !char.IsSurrogatePair(text[i], text[i + 1])) return false;
            text = text[(i + 2)..];
        }
    }

    // System.Text.Json replaces unpaired surrogates before byte replay can see them.
    // Reject them before serialization, including strings used as dictionary keys.
    private static void ValidateText(string? text)
    {
        if (text is not null && !IsWellFormedUtf16(text))
            throw new NotSupportedException($"Unpaired UTF-16 surrogate in a workflow value for {Format}.");
    }

    private static void ValidateTextLeaf(object value)
    {
        if (value is string text) ValidateText(text);
        else if (value is Uri uri) ValidateText(uri.OriginalString);
        else if (value is char character && char.IsSurrogate(character))
            throw new NotSupportedException($"A surrogate cannot round-trip as a single character through {Format}.");
    }

    private static void ValidateGraph(
        object? value,
        Type declaredType,
        HashSet<object> activeReferences,
        bool inspectProperties = true)
    {
        if (value is null)
        {
            return;
        }

        declaredType = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
        var runtimeType = value.GetType();
        if (value is global::OrcaCore.WorkflowFailure failure)
        {
            ValidateFailure(failure, activeReferences);
            return;
        }

        if (value is global::OrcaCore.AuthoredLocation)
        {
            return;
        }

        if (value is global::OrcaCore.FailureOccurrence occurrence)
        {
            if (occurrence is global::OrcaCore.FailureOccurrence.Branch branch)
                ValidateText(branch.BranchId.Value);
            if (occurrence is not (
                    global::OrcaCore.FailureOccurrence.Root or
                    global::OrcaCore.FailureOccurrence.Branch or
                    global::OrcaCore.FailureOccurrence.Item))
            {
                throw UnsupportedPolymorphism(runtimeType, declaredType);
            }

            return;
        }

        if (TryGetDictionaryTypes(declaredType, out var keyType, out var valueType))
        {
            if (!IsSupportedDictionaryRuntimeType(runtimeType, keyType, valueType))
            {
                throw UnsupportedCollection(runtimeType, declaredType);
            }

            var trackedDictionary = !runtimeType.IsValueType;
            if (trackedDictionary && !activeReferences.Add(value))
            {
                throw new JsonException($"Cyclic payload graph is not supported by {Format}.");
            }

            try
            {
                foreach (DictionaryEntry entry in (IDictionary)value)
                {
                    ValidateGraph(entry.Key, keyType, activeReferences, inspectProperties);
                    ValidateGraph(entry.Value, valueType, activeReferences, inspectProperties);
                }
            }
            finally
            {
                if (trackedDictionary)
                {
                    activeReferences.Remove(value);
                }
            }

            return;
        }

        if (TryGetSequenceElementType(declaredType, out var elementType))
        {
            if (!IsSupportedSequenceRuntimeType(runtimeType, declaredType, elementType))
            {
                throw UnsupportedCollection(runtimeType, declaredType);
            }

            var trackedCollection = !runtimeType.IsValueType;
            if (trackedCollection && !activeReferences.Add(value))
            {
                throw new JsonException($"Cyclic payload graph is not supported by {Format}.");
            }

            try
            {
                foreach (var item in (IEnumerable)value)
                {
                    ValidateGraph(item, elementType, activeReferences, inspectProperties);
                }
            }
            finally
            {
                if (trackedCollection)
                {
                    activeReferences.Remove(value);
                }
            }

            return;
        }

        var generated = global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.Seal();
        if (runtimeType != declaredType)
        {
            var approved = generated is not null
                ? generated.GetTypeInfo(declaredType).PolymorphismOptions?.DerivedTypes.Any(derived => derived.DerivedType == runtimeType) == true
                : declaredType.GetCustomAttributes<JsonDerivedTypeAttribute>(inherit: false).Any(attribute => attribute.DerivedType == runtimeType);
            if (!approved) throw UnsupportedPolymorphism(runtimeType, declaredType);
        }

        if (IsLeafType(runtimeType) || !inspectProperties)
        {
            ValidateTextLeaf(value);
            return;
        }

        var tracked = !runtimeType.IsValueType;
        if (tracked && !activeReferences.Add(value))
        {
            throw new JsonException($"Cyclic payload graph is not supported by {Format}.");
        }

        try
        {
            if (generated is not null)
            {
                foreach (var property in generated.GetTypeInfo(runtimeType).Properties)
                    if (property.Get is not null && IsPrevalidatedProperty(property))
                        ValidateGraph(property.Get(value), property.PropertyType, activeReferences);
            }
            else
            {
                if (!global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.DynamicCodeEnabled ||
            !global::OrcaCore.Internal.WorkflowJsonMetadataRegistry.LegacyReflectionEnabled)
                    throw new InvalidOperationException("Reflection workflow metadata is unavailable.");
                ValidateLegacyMembers(value, runtimeType, activeReferences);
            }
        }
        finally
        {
            if (tracked)
            {
                activeReferences.Remove(value);
            }
        }
    }

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Unconfigured legacy JIT graph member discovery only.")]
    private static void ValidateLegacyMembers(object value, Type runtimeType, HashSet<object> activeReferences)
    {
            foreach (var property in runtimeType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.GetMethod is null ||
                    property.GetIndexParameters().Length != 0 ||
                    property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition ==
                    JsonIgnoreCondition.Always)
                {
                    continue;
                }

                ValidateGraph(property.GetValue(value), property.PropertyType, activeReferences);
            }
    }

    private static bool TryGetDictionaryTypes(
        Type declaredType,
        out Type keyType,
        out Type valueType)
    {
        if (declaredType.IsGenericType &&
            declaredType.GetGenericTypeDefinition() is var definition &&
            (definition == typeof(Dictionary<,>) ||
             definition == typeof(IDictionary<,>) ||
             definition == typeof(IReadOnlyDictionary<,>)))
        {
            var arguments = declaredType.GetGenericArguments();
            keyType = arguments[0];
            valueType = arguments[1];
            return true;
        }

        keyType = null!;
        valueType = null!;
        return false;
    }

    private static bool TryGetSequenceElementType(Type declaredType, out Type elementType)
    {
        if (declaredType.IsArray && declaredType.GetArrayRank() == 1)
        {
            elementType = declaredType.GetElementType()!;
            return true;
        }

        if (declaredType.IsGenericType &&
            declaredType.GetGenericTypeDefinition() is var definition &&
            (definition == typeof(List<>) ||
             definition == typeof(IList<>) ||
             definition == typeof(IReadOnlyList<>)))
        {
            elementType = declaredType.GetGenericArguments()[0];
            return true;
        }

        elementType = null!;
        return false;
    }

    private static bool IsSupportedDictionaryRuntimeType(
        Type runtimeType,
        Type keyType,
        Type valueType) =>
        runtimeType.IsGenericType &&
        runtimeType.GetGenericTypeDefinition() == typeof(Dictionary<,>) &&
        runtimeType.GetGenericArguments().SequenceEqual([keyType, valueType]);

    private static bool IsSupportedSequenceRuntimeType(
        Type runtimeType,
        Type declaredType,
        Type elementType)
    {
        if (declaredType.IsArray)
        {
            return runtimeType == declaredType;
        }

        if (runtimeType.IsArray)
        {
            return runtimeType.GetArrayRank() == 1 &&
                   runtimeType.GetElementType() == elementType;
        }

        return runtimeType.IsGenericType &&
               runtimeType.GetGenericTypeDefinition() == typeof(List<>) &&
               runtimeType.GetGenericArguments()[0] == elementType;
    }

    private static bool IsCollectionLike(Type type) =>
        type != typeof(string) && typeof(IEnumerable).IsAssignableFrom(type);

    private static bool IsLeafType(Type type)
    {
        return type.IsPrimitive ||
               type.IsEnum ||
               type == typeof(string) ||
               type == typeof(decimal) ||
               type == typeof(DateTime) ||
               type == typeof(DateTimeOffset) ||
               type == typeof(TimeSpan) ||
               type == typeof(Guid) ||
               type == typeof(Uri);
    }

    private static NotSupportedException UnsupportedPolymorphism(Type runtimeType, Type declaredType)
    {
        return new NotSupportedException(
            $"Unapproved polymorphic payload '{runtimeType.FullName}' for declared type " +
            $"'{declaredType.FullName}' is not supported by {Format}.");
    }

    private static NotSupportedException UnsupportedCollection(Type runtimeType, Type declaredType)
    {
        return new NotSupportedException(
            $"Collection payload '{runtimeType.FullName}' for declared type '{declaredType.FullName}' " +
            $"is outside the fixed sequence/map allowlist for {Format}.");
    }

    private static void ValidateFailure(
        global::OrcaCore.WorkflowFailure failure,
        HashSet<object> activeReferences)
    {
        if (!activeReferences.Add(failure))
        {
            throw new JsonException($"Cyclic payload graph is not supported by {Format}.");
        }

        try
        {
            ValidateText(failure.Code);
            ValidateText(failure.Message);
            ValidateText(failure.ExceptionType);
            ValidateGraph(
                failure.AuthoredLocation,
                typeof(global::OrcaCore.AuthoredLocation),
                activeReferences);
            ValidateGraph(
                failure.Occurrence,
                typeof(global::OrcaCore.FailureOccurrence),
                activeReferences);
            foreach (var cause in failure.Causes)
            {
                ValidateFailure(cause, activeReferences);
            }
        }
        finally
        {
            activeReferences.Remove(failure);
        }
    }

    // Validate each actual serializer read, including fields and nonpublic getters.
    // Do not walk its properties here: that would invoke nested getters again.
    internal static void ValidateSerializedMembers(JsonTypeInfo info)
    {
        foreach (var property in info.Properties)
        {
            if (property.Get is not { } getter) continue;
            var declaredType = property.PropertyType;
            var valueType = Nullable.GetUnderlyingType(declaredType) ?? declaredType;
            var leaf = IsLeafType(valueType);
            property.Get = owner =>
            {
                var value = getter(owner);
                if (value is null) return null;
                if (leaf && value.GetType() == valueType)
                    ValidateTextLeaf(value);
                else
                    ValidateGraph(value, declaredType, new HashSet<object>(ReferenceEqualityComparer.Instance), inspectProperties: false);
                return value;
            };
        }
    }

    private static bool IsPrevalidatedProperty(JsonPropertyInfo property) =>
        property.AttributeProvider is PropertyInfo member &&
        (member.GetMethod?.IsPublic == true || member.SetMethod?.IsPublic == true);

    [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Unconfigured legacy JIT serializer metadata only.")]
    private static JsonSerializerOptions CreateSerializerOptions()
    {
        var options = new JsonSerializerOptions
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ValidateSerializedMembers } }
        };
        options.Converters.Add(new AuthoredLocationJsonConverter());
        options.Converters.Add(new FailureOccurrenceJsonConverter());
        options.Converters.Add(new WorkflowFailureJsonConverter());
        options.MakeReadOnly();
        return options;
    }
}
