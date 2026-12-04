using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed class PackageConsumerInfrastructureGuards
{
    [Fact]
    public void Fixtures_ArePackageReferenceOnlyAndUseExactLocalFeed()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var fixtureRoot = Path.Combine(root, "tests", "OrcaCore.DeveloperSurface.Guards", "PackageFixtures");
        var definitions = FixtureDefinitions.Read<PackageConsumerFixture[]>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/package-consumer-fixtures.json");

        definitions.Should().HaveCount(9);
        definitions.Select(x => x.Id).Should().OnlyHaveUniqueItems();
        definitions.Should().OnlyContain(x =>
            x.TurnsGreenSection == 7 || x.TurnsGreenSection == 8);
        definitions.Where(x => x.GuardTask is not null).Should().OnlyContain(x =>
            x.GuardTask == "7.24" && x.TurnsGreenTask != null);
        foreach (var fixture in definitions.Where(x => x.GuardTask is not null))
            _ = Version.Parse(fixture.TurnsGreenTask!);

        var tasks = File.ReadAllText(Path.Combine(root, "openspec", "changes",
            "reshape-developer-facing-interfaces", "tasks.md"));
        Regex.Matches(tasks, @"(?m)^- \[[ x]\] 7\.27\b").Should().ContainSingle();
        var ingressTaskComplete = Regex.IsMatch(tasks, @"(?m)^- \[x\] 7\.27\b");
        var shimFixtureIds = ingressTaskComplete
            ? new HashSet<string>(StringComparer.Ordinal)
            : new HashSet<string>(["postgresql-durable", "callback-ingress"], StringComparer.Ordinal);

        foreach (var fixture in definitions)
        {
            var projectPath = Path.Combine(fixtureRoot, fixture.Project.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(projectPath).Should().BeTrue($"{fixture.Id} project must exist");
            var fixtureDirectory = Path.GetDirectoryName(projectPath)!;
            var expectedSources = shimFixtureIds.Contains(fixture.Id)
                ? new[] { "MissingNamespaceShim.cs", "Program.cs" }
                : new[] { "Program.cs" };
            Directory.GetFiles(fixtureDirectory, "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal) &&
                               !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                .Select(path => Path.GetRelativePath(fixtureDirectory, path).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.Ordinal)
                .Should().Equal(expectedSources, $"{fixture.Id} must compile only its reviewed consumer sources");

            if (shimFixtureIds.Contains(fixture.Id))
            {
                var shim = File.ReadAllText(Path.Combine(fixtureDirectory, "MissingNamespaceShim.cs"));
                Regex.IsMatch(shim, @"\b(?:class|record|struct|interface|enum|delegate)\b", RegexOptions.CultureInvariant)
                    .Should().BeFalse($"{fixture.Id} shim must never substitute a fixture-local product type");
                Regex.Replace(shim, @"(?m)^\s*//.*(?:\r?\n|$)", string.Empty).Trim()
                    .Should().Be("namespace OrcaCore.Durable.Hosting;",
                        $"{fixture.Id} shim may contain only the empty compiler-progress namespace");
            }

            var project = XDocument.Load(projectPath);
            project.Descendants("ProjectReference").Should().BeEmpty();
            project.Descendants("Reference").Should().BeEmpty();
            project.Descendants("Compile").Should().BeEmpty();
            var packages = project.Descendants("PackageReference").Select(x => x.Attribute("Include")?.Value).ToArray();
            packages.Should().Equal(fixture.Packages);
        }

        var props = XDocument.Load(Path.Combine(fixtureRoot, "Directory.Build.props"));
        props.Descendants("RestoreSources").Single().Value.Replace('\\', '/')
            .Should().Be("$(MSBuildThisFileDirectory)../../../artifacts/phase0-packages");
        props.Descendants("RestoreFallbackFolders").Single().Value.Replace('\\', '/')
            .Should().Be("$(UserProfile)/.nuget/packages",
                "third-party packages may reuse the host cache while every OrcaCore package comes from the exact local feed");
        props.Descendants("RestoreIgnoreFailedSources").Single().Value.Should().Be("false");
        var central = XDocument.Load(Path.Combine(fixtureRoot, "Directory.Packages.props"));
        central.Descendants("PackageVersion").Should().OnlyContain(x =>
            x.Attribute("Version") != null && x.Attribute("Version")!.Value == "0.0.0-phase0");
        central.Descendants("PackageVersion").Select(x => x.Attribute("Include")?.Value)
            .Should().BeEquivalentTo(definitions.SelectMany(x => x.Packages).Distinct());
    }

    [Fact]
    public void FixtureRoles_HaveExactDirectPackageSelections()
    {
        var definitions = FixtureDefinitions.Read<PackageConsumerFixture[]>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/package-consumer-fixtures.json");
        var contract = FixtureDefinitions.Read<V1PublicContract>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json");
        var packagesById = contract.Packages.ToDictionary(x => x.Id, StringComparer.Ordinal);

        foreach (var fixture in definitions)
        {
            fixture.Packages.Should().OnlyContain(packageId => packagesById.ContainsKey(packageId));
            var closure = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(fixture.Packages);
            while (pending.TryPop(out var packageId))
            {
                foreach (var dependency in packagesById[packageId].Dependencies)
                {
                    if (closure.Add(dependency)) pending.Push(dependency);
                }
            }

            closure.ExceptWith(fixture.Packages);
            fixture.TransitivePackages.Should().BeEquivalentTo(closure,
                $"{fixture.Id} must record the full transitive closure of its direct package references");
        }

        definitions.Single(x => x.Id == "primary-package").Packages.Should().Equal("OrcaCore");
        definitions.Single(x => x.Id == "minimal-ephemeral").Packages.Should().Equal("OrcaCore", "OrcaCore.Engine.Ephemeral");
        definitions.Single(x => x.Id == "provider-custom-host").Packages.Should().Equal(
            "OrcaCore", "OrcaCore.Runtime.Protocol", "OrcaCore.Provider.Abstractions");
        definitions.Where(x => x.Id != "provider-custom-host").SelectMany(x => x.Packages)
            .Should().NotContain(new[] { "OrcaCore.Runtime.Protocol", "OrcaCore.Provider.Abstractions" });
        definitions.Single(x => x.Id == "kubernetes-companion").Packages
            .Should().NotContain(x => x.Contains("Kubernetes", StringComparison.Ordinal) || x.Contains("AWS", StringComparison.Ordinal));
    }
}

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed class PackageConsumerProductGuards
{
    [Fact]
    public void LocalFeed_ContainsEveryExactManifestPackageWithDeclaredDependencies()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var feed = Path.Combine(root, "artifacts", "phase0-packages");
        var contract = FixtureDefinitions.Read<V1PublicContract>(
            "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json");
        var productIds = contract.Packages.Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var frameworkAssemblies = Directory.EnumerateFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll")
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Directory.Exists(feed).Should().BeTrue("the Phase 0 pack command must create the local feed");
        foreach (var package in contract.Packages)
        {
            var path = Path.Combine(feed, $"{package.Id}.0.0.0-phase0.nupkg");
            File.Exists(path).Should().BeTrue($"{package.Id} must be packed at the exact verification version");
            if (!File.Exists(path)) continue;
            using var archive = ZipFile.OpenRead(path);
            var nuspec = archive.Entries.Single(x => x.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
            using var stream = nuspec.Open();
            var document = XDocument.Load(stream);
            document.Descendants().Single(x => x.Name.LocalName == "id").Value.Should().Be(package.Id);
            document.Descendants().Single(x => x.Name.LocalName == "version").Value.Should().Be("0.0.0-phase0");
            var dependencies = document.Descendants().Where(x => x.Name.LocalName == "dependency")
                .Select(x => x.Attribute("id")?.Value)
                .OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            dependencies.Where(id => id.StartsWith("OrcaCore", StringComparison.Ordinal))
                .Should().BeEquivalentTo(package.Dependencies);
            dependencies.Should().OnlyContain(id => productIds.Contains(id) || IsAllowedExternalReference(package.Id, id),
                $"{package.Id} package dependencies must exclude companion and orchestration SDKs");
            var assembly = archive.Entries.Should().ContainSingle(entry =>
                    entry.FullName.StartsWith("lib/", StringComparison.Ordinal) &&
                    entry.FullName.EndsWith(".dll", StringComparison.Ordinal)).Subject;
            Path.GetFileName(assembly.FullName).Should().Be($"{package.Id}.dll");
            using var packed = assembly.Open();
            using var bytes = new MemoryStream();
            packed.CopyTo(bytes);
            bytes.Position = 0;
            using var image = new PEReader(bytes);
            var metadata = image.GetMetadataReader();
            metadata.GetString(metadata.GetAssemblyDefinition().Name).Should().Be(package.Id);
            var references = metadata.AssemblyReferences.Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();
            references.Should().OnlyContain(name => productIds.Contains(name) ||
                frameworkAssemblies.Contains(name) || IsAllowedExternalReference(package.Id, name),
                $"{package.Id} compiled references must exclude companion and orchestration SDKs");
            if (package.Id is not ("OrcaCore.Dag" or "OrcaCore.Dag.Hosting"))
            {
                dependencies.Concat(references).Should().NotContain(name =>
                    name.Equals("OrcaCore.Dag", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("OrcaCore.Dag.", StringComparison.OrdinalIgnoreCase),
                    $"{package.Id} cannot depend on either opt-in DAG package");
            }
        }
    }

    private static bool IsAllowedExternalReference(string package, string name) =>
        name is "Microsoft.Extensions.Configuration.Abstractions" or "Microsoft.Extensions.DependencyInjection" or
            "Microsoft.Extensions.DependencyInjection.Abstractions" or "Microsoft.Extensions.Hosting.Abstractions" or
            "Microsoft.Extensions.Logging" or "Microsoft.Extensions.Logging.Abstractions" or "Microsoft.Extensions.Options" ||
        package == "OrcaCore.Providers.PostgreSql" && name is ("Npgsql" or "Dapper") ||
        package == "OrcaCore.Providers.SqlServer" && name is ("Microsoft.Data.SqlClient" or "System.Security.Cryptography.Pkcs");

    [Fact]
    public void KubernetesCompanion_HasOneWaySampleProjectReferences()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var companion = Path.GetFullPath(Path.Combine(root, "samples", "OrcaCore.KubernetesCompanion", "OrcaCore.KubernetesCompanion.csproj"));
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        static string Resolve(string directory, string path) =>
            Path.GetFullPath(Path.Combine(directory, path.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar)));

        XDocument.Load(Path.Combine(root, "OrcaCore.slnx")).Descendants("Project")
            .Select(project => Resolve(root, (string)project.Attribute("Path")!))
            .Count(path => comparer.Equals(path, companion)).Should().Be(1);

        var project = XDocument.Load(companion);
        project.Descendants("OutputType").Should().ContainSingle().Which.Value.Should().Be("Exe");
        project.Descendants("IsPackable").Should().ContainSingle().Which.Value.Should().Be("false");
        project.Descendants("ProjectReference")
            .Select(reference => Resolve(Path.GetDirectoryName(companion)!, (string)reference.Attribute("Include")!))
            .Should().BeEquivalentTo(new[]
            {
                Resolve(root, "src/OrcaCore.Abstractions/OrcaCore.csproj"),
                Resolve(root, "src/OrcaCore.Durable.Hosting/OrcaCore.Durable.Hosting.csproj"),
                Resolve(root, "src/OrcaCore.Providers.PostgreSql/OrcaCore.Providers.PostgreSql.csproj")
            });

        foreach (var sourceProject in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            XDocument.Load(sourceProject).Descendants("ProjectReference")
                .Select(reference => Resolve(Path.GetDirectoryName(sourceProject)!, (string)reference.Attribute("Include")!))
                .Should().NotContain(path => comparer.Equals(path, companion),
                    "product projects must not reference the application-owned companion");
        }
    }

    [Fact]
    public void ProductProjects_IsolateProviderNativeDependenciesAndShipNoTelemetrySdk()
    {
        var root = Path.Combine(FixtureDefinitions.RepositoryRoot(), "src");
        var projects = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Select(path => (Path: path, Document: XDocument.Load(path)))
            .ToArray();
        var references = projects.SelectMany(project => project.Document.Descendants("PackageReference")
                .Select(reference => (
                    Project: Path.GetFileNameWithoutExtension(project.Path),
                    Package: reference.Attribute("Include")?.Value)))
            .Where(reference => reference.Package is not null)
            .ToArray();

        references.Should().NotContain(reference =>
            reference.Package!.StartsWith("OpenTelemetry", StringComparison.Ordinal),
            "SDK and exporter registration is host-owned");
        references.Should().NotContain(reference =>
            reference.Package!.StartsWith("MassTransit", StringComparison.Ordinal) ||
            reference.Package.StartsWith("Rebus", StringComparison.Ordinal) ||
            reference.Package.StartsWith("AWSSDK.SimpleNotificationService", StringComparison.Ordinal) ||
            reference.Package.StartsWith("AWSSDK.SQS", StringComparison.Ordinal) ||
            reference.Package.StartsWith("RabbitMQ.Client", StringComparison.Ordinal),
            "broker SDK dependencies belong to application-owned adapters, never OrcaCore product packages");
        references.Where(reference => reference.Package is "Npgsql" or "Dapper")
            .Should().OnlyContain(reference => reference.Project == "OrcaCore.Providers.PostgreSql",
                "provider-native dependencies stay inside their owning provider");
        references.Where(reference => reference.Package == "Microsoft.Data.SqlClient")
            .Should().OnlyContain(reference => reference.Project == "OrcaCore.Providers.SqlServer",
                "provider-native dependencies stay inside their owning provider");
    }

    [Fact]
    public void BrokerAdapterExamples_UseOnlyTheApplicationIngressAndDispatcherBoundary()
    {
        var root = FixtureDefinitions.RepositoryRoot();
        var sampleRoot = Path.Combine(root, "samples", "OrcaCore.SampleHost");
        var adapterRoot = Path.Combine(sampleRoot, "BrokerAdapters");
        var project = XDocument.Load(Path.Combine(
            adapterRoot,
            "OrcaCore.SampleHost.BrokerAdapters.csproj"));
        var source = File.ReadAllText(Path.Combine(
            adapterRoot,
            "BrokerAdapterExamples.cs"));

        project.Descendants("DisableTransitiveProjectReferences")
            .Should().ContainSingle()
            .Which.Value.Should().Be("true");
        project.Descendants("ProjectReference")
            .Select(reference => Path.GetFileNameWithoutExtension(reference.Attribute("Include")?.Value.Replace('\\', '/')))
            .OrderBy(name => name, StringComparer.Ordinal)
            .Should().Equal("OrcaCore", "OrcaCore.Durable.Hosting");
        project.Descendants("PackageReference")
            .Select(reference => reference.Attribute("Include")?.Value)
            .Should().NotContain(package =>
                package != null &&
                (package.StartsWith("MassTransit", StringComparison.Ordinal) ||
                 package.StartsWith("Rebus", StringComparison.Ordinal) ||
                 package.StartsWith("AWSSDK.", StringComparison.Ordinal) ||
                 package.StartsWith("RabbitMQ.Client", StringComparison.Ordinal)));
        source.Should().Contain("MassTransitStyleWorkflowEventAdapter")
            .And.Contain("RebusStyleWorkflowEventAdapter")
            .And.Contain("SnsSqsStyleWorkflowEventAdapter")
            .And.Contain("IWorkflowEventIngress")
            .And.Contain("IWorkflowEventDispatcher")
            .And.Contain("WorkflowEventAcceptanceResult.Accepted")
            .And.Contain("WorkflowEventAcceptanceResult.Duplicate")
            .And.NotContain("OrcaCore.Abstractions.Providers")
            .And.NotContain("OrcaCore.Runtime.Protocol");
    }
}
