using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Definitions;
using Xunit;

namespace OrcaCore.Core.Tests.Compilation;

[Trait("AC", "AC-664")]
public sealed class SubscriptionContractTests
{
    private static readonly EventName FamilyName = EventName.Create("invoice");
    private static readonly WorkflowEventContract<Payment> Paid = Member<Payment>("paid");
    private static readonly WorkflowEventContract<Refund> Refunded = Member<Refund>("refunded");
    private static readonly WorkflowSubscription<IChange> First = WorkflowSubscription<IChange>.For(FamilyName, Paid);
    private static readonly WorkflowSubscription<IChange> Both = First.Or(Refunded);
    private static readonly WorkflowSubscription<IChange> Reversed =
        WorkflowSubscription<IChange>.For(FamilyName, Refunded).Or(Paid);

    private static WorkflowEventContract<T> Member<T>(string name, int version = 1) =>
        WorkflowEventContract<T>.Create(EventName.Create(name), new EventContractVersion(version));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeclarationsArePassive_AndLoopsAndConditionalsUseTheSameFrozenFamily(bool durable)
    {
        var calls = 0;
        CorrelationId Filter(ReadOnlyStateSnapshot<int[]> state)
        {
            calls++;
            state.Value[0]++;
            return CorrelationId.Create(state.Value[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        var timeout = TimeSpan.FromSeconds(2);
        object definition = durable
            ? Workflow.Durable<int[]>(DefinitionId.New(), DefinitionVersion.Initial).Init<int[]>(n => n)
                .Subscribe(Both, Filter).While(_ => true, b => b.Wait(Reversed, timeout))
                .If(_ => true, b => b.Wait(Both)).Wait(Both).End().Build()
            : Workflow.Ephemeral<int[]>(DefinitionId.New(), DefinitionVersion.Initial).Init<int[]>(n => n)
                .Subscribe(Both, Filter).While(_ => true, b => b.Wait(Reversed, timeout))
                .If(_ => true, b => b.Wait(Both)).Wait(Both).End().Build();
        var plan = SubscriptionProbe.Plan<int[]>(definition);
        var declaration = Assert.Single(plan.Subscriptions);
        Assert.Equal(0, calls);
        Assert.Equal(typeof(IChange), declaration.Family);
        Assert.Equal(FamilyName, declaration.Name);
        Assert.Equal([Paid, Refunded], declaration.Contracts);
        var state = new[] { 42 };
        Assert.Equal(CorrelationId.Create("43"), declaration.Resolve(state));
        Assert.Equal(1, calls);
        Assert.Equal(42, state[0]);
        Assert.Equal("root/2", plan.GetInstruction(plan.Instructions[0].NextInstructionId!.Value).Path);
        var waits = plan.Instructions.Where(i => i.Kind == CompiledInstructionKind.Wait).ToArray();
        Assert.Equal(["root/2/body/0", "root/3/then/0", "root/4"], waits.Select(w => w.Path));
        Assert.Equal(timeout, waits[0].WaitTimeout);
        Assert.Null(waits[1].WaitTimeout);
        Assert.All(waits, w =>
        {
            Assert.Same(declaration, w.Subscription);
            Assert.Null(w.Operation);
            Assert.Equal(durable ? WorkflowWaitMode.Cold : WorkflowWaitMode.Resident, w.WaitMode);
            Assert.Equal(2, plan.Contracts.Events.Count(e => e.Path.StartsWith(w.Path + "/", StringComparison.Ordinal)));
        });
    }

    [Fact]
    public void MembershipIsOrderIndependentAndFutureVersionsRequireNewBindings()
    {
        var before = SubscriptionProbe.Compile(First);
        var both = SubscriptionProbe.Compile(Both);
        var reordered = SubscriptionProbe.Compile(Reversed);
        var next = SubscriptionProbe.Compile(Both.Or(Member<Payment>("paid", 2)));
        Assert.Equal(both.Fingerprint, reordered.Fingerprint);
        Assert.Equal(both.Contracts.Canonical, reordered.Contracts.Canonical);
        Assert.NotEqual(before.Contracts.Digest, both.Contracts.Digest);
        Assert.NotEqual(next.Contracts.Digest, both.Contracts.Digest);
        Assert.NotEqual(next.Fingerprint, both.Fingerprint);
        Assert.Single(Assert.Single(before.Subscriptions).Contracts);
        Assert.Null(Assert.Single(before.Subscriptions).Resolve(1));
        var expanded = Assert.Single(next.Subscriptions);
        Assert.Equal(["paid", "paid", "refunded"], expanded.Contracts.Select(c => c.EventName.Value));
        Assert.Equal([1, 2, 1], expanded.Contracts.Select(c => c.Version.Value));
        using var manifest = JsonDocument.Parse(next.Contracts.Canonical);
        var declaration = Assert.Single(manifest.RootElement.GetProperty("subscriptions").EnumerateArray());
        Assert.Equal(expanded.BindingDigest, declaration.GetProperty("digest").GetString());
        Assert.Equal(3, declaration.GetProperty("members").GetArrayLength());
        Assert.DoesNotContain(nameof(Payment), next.Contracts.Canonical);
        var renamed = SubscriptionProbe.Compile(WorkflowSubscription<IChange>.For(FamilyName, Member<PaymentAlias>("paid")));
        Assert.Equal(before.Fingerprint, renamed.Fingerprint);
        Assert.NotEqual(before.Contracts.Digest, renamed.Contracts.Digest);
        Assert.Equal(Assert.Single(before.Contracts.Events).Digest, Assert.Single(renamed.Contracts.Events).Digest);

        var id = Guid.NewGuid();
        var contracts = new WorkflowContractSet();
        Assert.Null(contracts.Bind([new(id, 1, before.Fingerprint, before.Contracts)]));
        Assert.NotNull(contracts.Bind([new(id, 1, next.Fingerprint, next.Contracts)]));
        Assert.Null(contracts.Bind([new(id, 2, next.Fingerprint, next.Contracts)]));
        Assert.Equal(3, contracts.Snapshot().Mappings.Length);
    }

    [Theory]
    [Trait("AC", "AC-661")]
    [InlineData("duplicate-member", 1)]
    [InlineData("duplicate-name", 2)]
    [InlineData("overlap", 2)]
    [InlineData("late", 2)]
    [InlineData("undeclared", 1)]
    [InlineData("unused", 1)]
    [InlineData("wrong-family", 2)]
    [InlineData("wrong-member", 2)]
    [InlineData("wrong-set", 2)]
    [InlineData("abstract", 1)]
    public void InvalidDeclarationsReportTheOffendingAuthoredNode(string kind, int index)
    {
        var root = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        var invalid = kind switch
        {
            "duplicate-member" => root.Subscribe(First.Or(Paid)).Wait(First.Or(Paid)),
            "duplicate-name" => root.Subscribe(First).Subscribe(WorkflowSubscription<IChange>.For(FamilyName, Refunded)).Wait(First),
            "overlap" => root.Subscribe(First).Subscribe(WorkflowSubscription<Payment>.For(EventName.Create("again"), Paid)).Wait(First),
            "late" => root.Delay(TimeSpan.FromSeconds(1)).Subscribe(First).Wait(First),
            "undeclared" => root.Wait(First),
            "unused" => root.Subscribe(First),
            "wrong-family" => root.Subscribe(First).Wait(WorkflowSubscription<object>.For(FamilyName, Paid)),
            "wrong-member" => root.Subscribe(First).Wait(WorkflowSubscription<IChange>.For(FamilyName, Member<PaymentAlias>("paid"))),
            "wrong-set" => root.Subscribe(First).Wait(Both),
            "abstract" => root.Subscribe(WorkflowSubscription<IChange>.For(FamilyName, Member<IChange>("abstract"))),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        var result = invalid.End().TryBuild();
        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.Code == "SFE-AUTH-CAP-001" &&
            d.Location.Value == $"workflow:$/n:{index:D8}");
    }

    [Fact]
    public void EphemeralRejectsLateDeclarationAndNullOrNonpositiveArgumentsAreEager()
    {
        var root = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n);
        Assert.Throws<ArgumentNullException>(() => WorkflowSubscription<IChange>.For(null!, Paid));
        Assert.Throws<ArgumentNullException>(() => WorkflowSubscription<IChange>.For<Payment>(FamilyName, null!));
        Assert.Throws<ArgumentNullException>(() => Both.Or<Payment>(null!));
        Assert.Throws<ArgumentNullException>(() => root.Subscribe<IChange>(null!));
        Assert.Throws<ArgumentNullException>(() => root.Subscribe(Both, null!));
        Assert.Throws<ArgumentNullException>(() => root.Wait((WorkflowSubscription<IChange>)null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => root.Wait(Both, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => root.Wait(Both, TimeSpan.FromTicks(-1)));
        var end = root.Wait(Paid, _ => CorrelationId.Create("exact")).Subscribe(Both).Wait(Both).End();
        var error = Assert.Throws<WorkflowDefinitionException>(() => end.Build());
        Assert.Contains(error.Diagnostics, d => d.Code == "SFE-AUTH-CAP-001");
    }

    [Fact]
    public void SharedCallsDoNotExtendTheBranchLeaseItemOrDynamicSurface()
    {
        foreach (var type in new[] { typeof(DurableBranchBuilder<,>), typeof(EphemeralBranchBuilder<,>),
                     typeof(DurableItemBuilder<,>), typeof(EphemeralItemBuilder<,>),
                     typeof(DurableLeaseWorkflowBuilder<,>), typeof(DurableLeaseNestedBuilder<,>),
                     typeof(DurableLeaseBranchBuilder<,>), typeof(DurableLeaseItemBuilder<,>) })
            Assert.DoesNotContain(type.GetMethods(), m => m.Name == "Subscribe" || m.GetParameters().Any(p =>
                p.ParameterType.IsGenericType && p.ParameterType.GetGenericTypeDefinition() == typeof(WorkflowSubscription<>)));
        foreach (var type in new[] { typeof(EphemeralWorkflowBuilder<,>), typeof(DurableWorkflowBuilder<,>),
                     typeof(EphemeralNestedBuilder<,>), typeof(DurableNestedBuilder<,>) })
        {
            var methods = type.GetMethods();
            Assert.Equal(type.Name.Contains("Nested", StringComparison.Ordinal) ? 0 : 2, methods.Count(m => m.Name == "Subscribe"));
            Assert.Equal(6, methods.Count(m => m.Name == "Wait"));
            Assert.Equal(4, methods.Count(m => m.Name == "Wait" && m.GetParameters()[0].ParameterType.Name.StartsWith("WorkflowEventContract", StringComparison.Ordinal)));
        }
        foreach (var name in new[] { "For", "Or" })
        {
            var method = typeof(WorkflowSubscription<IChange>).GetMethod(name)!;
            var constraint = Assert.Single(method.GetGenericArguments());
            Assert.Equal(typeof(WorkflowSubscription<>).GetGenericArguments().Single(),
                Assert.Single(constraint.GetGenericParameterConstraints()));
            Assert.Throws<ArgumentException>(() => method.MakeGenericMethod(typeof(string)));
        }
        Assert.DoesNotContain(typeof(StepResult.WaitForEvent<>).GetConstructors(), c =>
            c.GetParameters().Any(p => p.ParameterType.IsGenericType &&
                p.ParameterType.GetGenericTypeDefinition() == typeof(WorkflowSubscription<>)));
        Assert.False(typeof(WorkflowEventContract).IsAssignableFrom(typeof(WorkflowSubscription<IChange>)));
        Assert.Equal(5, typeof(WorkflowEventRoute).GetNestedTypes(BindingFlags.Public).Length);
    }

    [Fact]
    [Trait("AC", "AC-663")]
    public void SharedWaitSnapshotDefensivelyCopiesAndPreservesUnfilteredNulls()
    {
        var location = Assert.Single(Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(n => n).Wait(First).End().TryBuild().Diagnostics).Location;
        var members = new List<WorkflowEventContract> { Refunded, Paid };
        var snapshot = new ActiveWaitSnapshot(WaitId.Parse(Guid.NewGuid().ToString()), location, null, null,
            DateTimeOffset.UnixEpoch, null, FamilyName, members);
        var copy = snapshot with { SubscriptionContracts = members };
        members.Clear();
        Assert.Null(snapshot.EventContract);
        Assert.Null(snapshot.CorrelationId);
        Assert.Equal([Paid, Refunded], snapshot.SubscriptionContracts);
        Assert.Equal([Paid, Refunded], copy.SubscriptionContracts);
        Assert.Throws<NotSupportedException>(() => ((IList<WorkflowEventContract>)snapshot.SubscriptionContracts).Clear());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("AC", "AC-662")]
    public void ProjectOnlyTheConcreteMatchedMemberAndRejectLookalikesBeforeDecoding(bool durable)
    {
        var plan = SubscriptionProbe.Compile(Both);
        var binding = Assert.Single(plan.Subscriptions);
        var fact = Assert.Single(plan.Contracts.Events, e => e.Name == "paid");
        using var metadata = JsonDocument.Parse(plan.Contracts.Canonical);
        var nominal = metadata.RootElement.GetProperty("events")[0].GetProperty("nominal").GetString();
        var cause = EventId.Create("invoice");
        var route = new WorkflowEventRoute.Subscriptions(durable ? DefinitionId.New() : null);
        var incoming = WorkflowInboundEvent<Payment>.Create(Paid, EventId.Create("payment"), CorrelationId.Create("1"),
            cause, DateTimeOffset.UnixEpoch, route, new Payment(7));
        Assert.Equal(route, incoming.Route);
        var payload = (ReadOnlyMemory<byte>)typeof(WorkflowInboundEvent).GetProperty("PayloadBytes",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(incoming)!;
        var constructor = typeof(EventEnvelope).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => c.GetParameters().Length == 10);
        EventEnvelope Resume(ReadOnlyMemory<byte> bytes, string? digest, string? proof) =>
            (EventEnvelope)constructor.Invoke([incoming.EventId, Paid, incoming.CorrelationId, incoming.OccurredAt,
                bytes, cause, proof, durable, fact.Digest, digest]);
        var actual = Resume(payload, binding.BindingDigest, nominal);
        var projected = Assert.IsType<Payment>(actual.GetPayload(Reversed));
        Assert.Equal(7, projected.Amount);
        Assert.NotSame(projected, actual.GetPayload(Paid));
        Assert.Equal(cause, actual.CausationEventId);
        var invalid = Resume("not-json"u8.ToArray(), binding.BindingDigest, nominal);
        Assert.Throws<ArgumentException>(() => invalid.GetPayload(First));
        Assert.Throws<ArgumentException>(() => invalid.GetPayload(WorkflowSubscription<object>.For(FamilyName, Paid).Or(Refunded)));
        Assert.Throws<ArgumentException>(() => invalid.GetPayload(WorkflowSubscription<IChange>.For(EventName.Create("Invoice"), Paid).Or(Refunded)));
        Assert.Throws<ArgumentException>(() => invalid.GetPayload(WorkflowSubscription<IChange>.For(FamilyName, Paid).Or(Member<PaymentAlias>("refunded"))));
        Assert.Throws<ArgumentException>(() => invalid.GetPayload(Member<PaymentAlias>("paid")));
        Assert.Throws<ArgumentException>(() => Resume(payload, null, nominal).GetPayload(Both));
        Assert.Throws<ArgumentException>(() => Resume(payload, binding.BindingDigest, null).GetPayload(Both));
        Assert.Throws<ArgumentException>(() => Resume(payload, binding.BindingDigest, null).GetPayload(Paid));
    }

    [Fact]
    [Trait("AC", "AC-662")]
    public void WaitTimeoutIdentifiesTheLostOccurrenceWithoutInventingAMember()
    {
        var key = CorrelationId.Create("invoice-42");
        var exact = Authoring.AuthoringContracts.WaitTimeout(Paid, key);
        Assert.Equal(Paid, exact.EventContract);
        Assert.Equal(key, exact.CorrelationId);
        Assert.Null(exact.SubscriptionName);
        foreach (var filter in new CorrelationId?[] { null, key })
        {
            var shared = Authoring.AuthoringContracts.WaitTimeout(FamilyName, filter);
            Assert.Equal("WF-WAIT-TIMEOUT", shared.Code);
            Assert.Equal(FamilyName, shared.SubscriptionName);
            Assert.Equal(filter, shared.CorrelationId);
            Assert.Null(shared.EventContract);
        }
    }

    [Fact]
    public void GeneratedClosureIncludesAllConcreteMembersAndNoFamilySerializer()
    {
        var context = new AssemblyLoadContext("generated-subscription", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(typeof(WorkflowJsonMetadata).Assembly.Location);
            context.LoadFromAssemblyPath(typeof(WorkflowContractManifest).Assembly.Location);
            var tests = context.LoadFromAssemblyPath(typeof(SubscriptionProbe).Assembly.Location);
            var probe = tests.GetType(typeof(SubscriptionProbe).FullName!, throwOnError: true)!;
            var result = (string[])probe.GetMethod(nameof(SubscriptionProbe.Generated))!.Invoke(null, null)!;
            Assert.Equal(SubscriptionProbe.Compile(Both).Contracts.Canonical, result[0]);
            Assert.Equal("SFE-TYPE-003", result[1]);
        }
        finally { context.Unload(); }
    }
}

internal static class SubscriptionProbe
{
    internal static CompiledWorkflowPlan Plan<TState>(object definition)
    {
        var runtime = definition.GetType().GetProperty("RuntimeDefinition", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((WorkflowDefinition<TState>)runtime.GetValue(definition)!).CompiledPlan;
    }

    internal static CompiledWorkflowPlan Compile(WorkflowSubscription<IChange> family) =>
        Plan<int>(Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(v => v)
            .Subscribe(family).Wait(family).End().Build());

    public static string[] Generated()
    {
        WorkflowJsonMetadata.Register<SubscriptionMetadata>();
        var family = WorkflowSubscription<IChange>.For(EventName.Create("invoice"),
                WorkflowEventContract<Payment>.Create(EventName.Create("paid"), EventContractVersion.Initial))
            .Or(WorkflowEventContract<Refund>.Create(EventName.Create("refunded"), EventContractVersion.Initial));
        var valid = Compile(family);
        var withMissingType = family.Or(WorkflowEventContract<PaymentAlias>.Create(
            EventName.Create("other"), EventContractVersion.Initial));
        var rejected = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(n => n)
            .Subscribe(withMissingType).Wait(withMissingType).End().TryBuild();
        return [valid.Contracts.Canonical, rejected.Diagnostics.Single().Code];
    }
}

internal interface IChange;
internal sealed record Payment(int Amount) : IChange;
internal sealed record PaymentAlias(int Amount) : IChange;
internal sealed record Refund(int Amount) : IChange;

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(Payment))]
[JsonSerializable(typeof(Refund))]
internal partial class SubscriptionMetadata : JsonSerializerContext;
