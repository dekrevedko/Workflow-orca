using System.Security.Cryptography;
using System.Text;

namespace OrcaCore.Internal;

// A persisted nominal verifier. It never resolves, loads or routes by a CLR name.
internal static class ResumedPayloadBinding
{
    private const string Prefix = "orcacore-resume-payload-v1:";
    private const string None = Prefix + "none";

    internal static string For(WorkflowEventContract contract) => ForType(contract.BoundPayloadType);

    internal static string ForType(Type? type) => type is not null
        ? Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(type.AssemblyQualifiedName
            ?? throw new InvalidOperationException("A durable payload requires a nominal deployed type identity."))))
        : None;

    internal static void Validate(string? binding)
    {
        if (binding is null || binding == None) return;
        if (!binding.StartsWith(Prefix, StringComparison.Ordinal) || binding.Length != Prefix.Length + 64 ||
            binding.AsSpan(Prefix.Length).ContainsAnyExcept("0123456789abcdef"))
            throw new InvalidOperationException("The durable awaited payload binding is malformed or has an unknown version.");
    }

    internal static string? Resolve(string? binding, WorkflowEventContract? authored)
    {
        Validate(binding);
        if (binding is not null && authored is not null && binding != For(authored))
            throw new InvalidOperationException("The durable awaited payload binding conflicts with its exact authored wait.");
        return binding ?? (authored is null ? null : For(authored));
    }

    internal static bool Allows(string? binding, WorkflowEventContract requested) => binding is not null && binding == For(requested);
}
