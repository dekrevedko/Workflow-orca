using System.Buffers;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;

namespace OrcaCore.Engine.Durable.Definitions;

internal sealed record ProtectedIssuer(string Name, int Version, string Digest);

// Configured by trusted hosting, independently of whether this particular worker can run it.
internal sealed record ProtectedStepDeclaration(Type Step, ProtectedIssuer Issuer, Type? TerminalValidator = null,
    string? Path = null, Guid? Definition = null, int? DefinitionVersion = null);

internal enum ProtectedVerdict { Rejected, RolledBack, Accepted, Terminal }

internal sealed record ProtectedEffectLookup(ProtectedIssuer Issuer, DurableProtectedDispatch Dispatch,
    DurableProtectedObservation? Submission = null, bool Failed = false);

internal sealed record ProtectedEffectReceipt(ProtectedIssuer Issuer, Guid Correlation, string OccurrenceDigest,
    ProtectedVerdict Verdict, string Id, string Reference, string? ExternalIncarnation = null,
    Guid? SubmissionCorrelation = null);

/// <summary>The pinned integration authenticates its durable records before returning them.
/// No authored result, exception or event can supply an observation.</summary>
internal interface IProtectedEffectSource
{
    ProtectedIssuer Issuer { get; }
    ValueTask<ProtectedEffectReceipt?> ReadAsync(ProtectedEffectLookup lookup, CancellationToken token);
}

/// <summary>Only the opaque correlation flows to the integration during the physical invocation.</summary>
internal sealed class ProtectedEffectScope : IDisposable
{
    private static readonly AsyncLocal<Guid?> Slot = new();
    private readonly Guid? previous = Slot.Value;
    internal ProtectedEffectScope(Guid? correlation) => Slot.Value = correlation;
    internal static Guid Correlation => Slot.Value ?? throw new InvalidOperationException("No protected dispatch.");
    public void Dispose() => Slot.Value = previous;
}

internal sealed class ProtectedExecutionPolicies
{
    private readonly ProtectedStepDeclaration[] declarations;
    private readonly Dictionary<ProtectedIssuer, IProtectedEffectSource> sources;

    internal ProtectedExecutionPolicies(IEnumerable<ProtectedStepDeclaration> declarations,
        IEnumerable<IProtectedEffectSource> sources)
    {
        this.declarations = declarations.ToArray();
        this.sources = sources.ToDictionary(source => source.Issuer);
        foreach (var rule in this.declarations)
        {
            ArgumentNullException.ThrowIfNull(rule.Step);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.Issuer.Name);
            ArgumentException.ThrowIfNullOrWhiteSpace(rule.Issuer.Digest);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rule.Issuer.Version);
            if (rule.Path is not null && rule.Definition is null)
                throw new ArgumentException("A protected step path requires a definition and version.");
            if (rule.Definition.HasValue != rule.DefinitionVersion.HasValue)
                throw new ArgumentException("A protected rule must specify both definition coordinates.");
        }
    }

    internal IProtectedEffectSource? Source(ProtectedIssuer issuer) =>
        sources.TryGetValue(issuer, out var source) && source.Issuer == issuer ? source : null;

    internal ProtectedStepDeclaration? Rule(CompiledWorkflowPlan plan, CompiledInstruction step) =>
        declarations.SingleOrDefault(rule => rule.Step == step.StepType &&
            (rule.Path is null || rule.Path == step.Path) &&
            (rule.Definition is null || rule.Definition == plan.DefinitionId.Value &&
                rule.DefinitionVersion == plan.DefinitionVersion.Value));

    private sealed class ReadPlan : IWorkflowDefinitionVisitor<CompiledWorkflowPlan>
    {
        public CompiledWorkflowPlan Visit<TState>(WorkflowDefinition<TState> definition) => definition.CompiledPlan;
    }

    internal WorkflowContractCandidate Bind(WorkflowContractCandidate candidate, object definition)
    {
        var plan = ((WorkflowDefinitionRuntimeMetadata)definition).Visit(new ReadPlan());
        var steps = plan.Instructions.Where(step => step.Kind == CompiledInstructionKind.Step &&
            step.Path.Contains("/lease/", StringComparison.Ordinal)).OrderBy(step => step.Path, StringComparer.Ordinal).ToArray();
        foreach (var rule in declarations.Where(rule => rule.Definition == plan.DefinitionId.Value &&
                     rule.DefinitionVersion == plan.DefinitionVersion.Value))
        {
            if (!steps.Any(step => step.StepType == rule.Step && (rule.Path is null || rule.Path == step.Path)))
                throw new InvalidOperationException($"No protected step matches {rule.Step} at {rule.Path ?? "any path"} " +
                    $"for definition {plan.DefinitionId} version {plan.DefinitionVersion}.");
        }
        var buffer = new ArrayBufferWriter<byte>();
        var eligible = true;
        var hasProtectedStep = false;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            foreach (var step in steps)
            {
                hasProtectedStep = true;
                writer.WriteStartObject();
                writer.WriteString("path", step.Path);
                var rule = Rule(plan, step);
                writer.WriteBoolean("external", rule?.TerminalValidator is not null);
                if (rule is not null)
                {
                    writer.WriteString("issuer", rule.Issuer.Name);
                    writer.WriteNumber("version", rule.Issuer.Version);
                    writer.WriteString("policy", rule.Issuer.Digest);
                    eligible &= Source(rule.Issuer) is not null;
                    if (rule.TerminalValidator is not null)
                        writer.WriteString("validation", Validator(plan, step, rule.TerminalValidator).Path);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }
        return hasProtectedStep ? candidate with
        {
            ProtectedExecution = Encoding.UTF8.GetString(buffer.WrittenSpan),
            CanExecuteLocally = eligible
        } : candidate;
    }

    // A dynamic wait advances directly to the validator. A structural wait lives between them.
    internal static CompiledInstruction Validator(CompiledWorkflowPlan plan, CompiledInstruction submit, Type validator)
    {
        CompiledInstruction? Next(CompiledInstruction step) =>
            plan.GetSequentialSuccessor(step.Id) is { } id ? plan.GetInstruction(id) : null;
        var next = Next(submit);
        if (next?.Kind == CompiledInstructionKind.Wait) next = Next(next);
        var prefix = submit.Path[..(submit.Path.LastIndexOf("/lease/", StringComparison.Ordinal) + "/lease/".Length)];
        return next is { Kind: CompiledInstructionKind.Step } && next.StepType == validator &&
               next.Path.StartsWith(prefix, StringComparison.Ordinal)
            ? next : throw new InvalidOperationException($"Missing immediate in-lease validator at {submit.Path}.");
    }
}
