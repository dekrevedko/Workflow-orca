using AwesomeAssertions;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.DeveloperSurface.Guards;

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed class Section7BSemanticValueGuards
{
    private static readonly string[] RouteKinds =
    [
        InboxRouteKinds.Direct,
        InboxRouteKinds.Correlation,
        InboxRouteKinds.DefinitionFanout,
        InboxRouteKinds.DefinitionFanoutTarget,
        InboxRouteKinds.StartOrDeliver
    ];

    private static readonly string[] PoisonCodes =
    [
        "definition-binding-unavailable",
        "inbox-continuation-failed",
        "inbox-envelope-missing",
        "start-intent-unresolvable",
        "direct-target-missing",
        "target-terminal",
        "ambiguous-active-wait",
        "fanout-target-missing",
        "fanout-target-terminal",
        "start-target-missing",
        "start-target-terminal",
        "start-intent-invalid",
        "start-binding-incompatible"
    ];

    private static readonly string[] OtherSemanticRepresentations =
    [
        OutboxKinds.Continue,
        OutboxKinds.WorkflowEvent,
        "workflow-event-materialization-failed",
        "pending-definition:"
    ];

    [Fact]
    public void Section7BSemanticValues_HaveOneNamedProductOwnerAndPermanentPolicy()
    {
        var productText = ProductSourceText();
        // The two complementary PostgreSQL partial-index predicates must use DDL
        // literals. Pin both predicates and still require exactly one C# owner.
        var ddl = File.ReadAllText(Path.Combine(FixtureDefinitions.RepositoryRoot(),
            "src", "OrcaCore.Providers.PostgreSql", "Migrations", "001_initial.sql"));
        var start = InboxRouteKinds.StartOrDeliver;
        ddl.Should().Contain($"where route_kind = '{start}' and instance_id is null;");
        ddl.Should().Contain($"where route_kind is distinct from '{start}' or instance_id is not null;");
        // The physical column whitelist participates in the SQL Server catalog fingerprint.
        // Exclude that exact list only. An additional discriminator literal still fails.
        const string columnList = "('family','key_text','lane','writer_key','destination','event_type','event_name','correlation')";
        productText.Split(columnList, StringSplitOptions.None).Should().HaveCount(2);
        productText = productText.Replace(columnList, string.Empty, StringComparison.Ordinal);
        foreach (var routeKind in RouteKinds)
        {
            CountRepresentations(productText, routeKind).Should().Be(routeKind == start ? 3 : 1,
                $"route discriminator '{routeKind}' is declared once by InboxRouteKinds");
        }

        CountRepresentations(productText, "start-definition-version-unavailable").Should().Be(0,
            "a missing local definition defers work to a compatible worker");

        foreach (var poisonCode in PoisonCodes)
        {
            CountRepresentations(productText, poisonCode).Should().Be(1,
                $"poison code '{poisonCode}' is declared once by DurableInboxPoisonCodes");
        }

        foreach (var representation in OtherSemanticRepresentations)
        {
            CountRepresentations(productText, representation).Should().Be(1,
                $"Section 7B semantic representation '{representation}' has one named product owner");
        }

        foreach (var storagePrefix in new[]
                 {
                     "direct|", "correlation|", "definition-fanout-target|", "direct-target|"
                 })
        {
            CountRepresentations(productText, storagePrefix).Should().Be(1,
                $"storage prefix '{storagePrefix}' has one provider-owned constant");
        }

        var conventions = File.ReadAllText(Path.Combine(
            FixtureDefinitions.RepositoryRoot(),
            "docs",
            "implementation",
            "02-engineering-conventions.md"));
        conventions.Should().Contain("exactly one named owner");
        conventions.Should().Contain("Intrinsic language and algorithmic values remain local");
    }

    [Fact]
    public void Section7BHardening_RemainsBoundedTypedAndStructurallyConsolidated()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var postgreSqlStore = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OrcaCore.Providers.PostgreSql",
            "PostgreSqlWorkflowStore.cs"));
        postgreSqlStore.Should().Contain("attempt >= options.StartIntentConflictRetryLimit");
        postgreSqlStore.Should().Contain("AcceptStartOrDeliverCoreAsync(request, attempt + 1");
        postgreSqlStore.Should().NotContain("return await AcceptStartOrDeliverAsync(request");
        var inboxRecovery = File.ReadAllText(Path.Combine(root, "src", "OrcaCore.Providers.PostgreSql",
            "PostgreSqlWorkflowStore.RecoveryInbox.cs"));
        Count(inboxRecovery, "FailDeliveryAsync(recordIdentity, expectedState").Should().Be(2);
        inboxRecovery.Should().Contain("await DeliveryAsync(connection, transaction, identity, token)");
        inboxRecovery.Should().Contain("await LoadTargetsAsync(connection, row, target, token, transaction)");
        postgreSqlStore.Should().Contain("RecoveryRules.CanApply(original, operation)");

        var postgreSqlOptions = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OrcaCore.Providers.PostgreSql",
            "PostgreSqlWorkflowStoreOptions.cs"));
        postgreSqlOptions.Should().Contain("DefaultStartIntentConflictRetryLimit = 3");

        var eventIngress = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OrcaCore.Engine.Durable",
            "Facade",
            "DurableWorkflowEventIngressCore.cs"));
        eventIngress.Should().Contain("MaximumDefinitionFanoutTargets = 1024");

        var inMemoryStore = File.ReadAllText(Path.Combine(
            root,
            "src",
            "OrcaCore.Providers.InMemory",
            "InMemoryWorkflowProvider.cs"));
        inMemoryStore.Should().Contain("ResolveInboxIdentityKind(recordIdentity)");

        var durableSource = string.Join('\n', Directory.EnumerateFiles(
                Path.Combine(root, "src", "OrcaCore.Engine.Durable"),
                "*.cs",
                SearchOption.AllDirectories)
            .Where(IsProductSource)
            .Select(File.ReadAllText));
        durableSource.Should().NotContain("DurableWorkflowValueFingerprint");
        durableSource.Should().Contain("DurableWorkflowInputFingerprint.Create(value)");
        durableSource.Should().Contain("DurableWorkflowInputFingerprint.Create(inputPayload)");
        durableSource.Should().Contain("catch (NotSupportedException)");
    }

    private static string ProductSourceText()
    {
        var root = Path.Combine(FixtureDefinitions.RepositoryRoot(), "src");
        return string.Join('\n', Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => Path.GetExtension(path) is ".cs" or ".sql")
            .Where(IsProductSource)
            .Order(StringComparer.Ordinal)
            .Select(File.ReadAllText));
    }

    private static bool IsProductSource(string path) =>
        !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase) &&
        !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
            StringComparison.OrdinalIgnoreCase);

    private static int CountRepresentations(string source, string value) =>
        Count(source, $"\"{value}\"") + Count(source, $"'{value}'");

    private static int Count(string source, string value)
    {
        var count = 0;
        for (var index = 0; (index = source.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += value.Length)
        {
            count++;
        }

        return count;
    }
}
