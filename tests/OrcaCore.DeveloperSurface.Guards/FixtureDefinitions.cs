using System.Text.Json;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed record ExpectedRedScenario(
    string Id,
    string TaskId,
    string Contract,
    string ExpectedFailure,
    string TurnsGreenTask);

public sealed record PackageConsumerFixture(
    string Id,
    string Project,
    string[] Packages,
    string[] TransitivePackages,
    int TurnsGreenSection,
    string? TurnsGreenTask,
    string? GuardTask);

public sealed record GuardScenario(
    string Id,
    string TaskId,
    string Setup,
    string Assertion,
    string ExpectedRed,
    string TurnsGreenTask);

internal static class FixtureDefinitions
{
    internal static string RepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "OrcaCore.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("Could not locate repository root.");
    }

    internal static T Read<T>(string relativePath)
    {
        var path = Path.Combine(RepositoryRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        return JsonSerializer.Deserialize<T>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidOperationException($"Fixture '{relativePath}' is empty.");
    }
}

// The pre-2.4 receipts pin whole documents and individual requirement blocks.
// Authenticate the actual files first. Only historical checks use the prior spelling.
internal static class OpenSpec24History
{
    private const string Fixture = "tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-24.json";
    private const string Digest = "0c398e976c8228b3c58af0c813cc9beabbc1e0eb6f0872cf409c279d1be40bf1";
    private const string Scope = "\n\n#### Scenario: Contract checks across all cases\n";
    private const string Detail = "without a separate example\n\n";
    private const string Purpose = "Define how workflows compile into stable plans, how the runtime schedules fibers and joins, and how structured execution preserves ordering and bounded concurrency.";
    private const string OriginalPurpose = "TBD - created by archiving change adopt-structured-fiber-execution. Update Purpose after archive.";

    private sealed record Edit(string Heading, string? Join, string[]? Predecessor);
    private sealed record Document(string Original, string Current, Edit[] Edits);
    private static readonly string Root = FixtureDefinitions.RepositoryRoot();
    private static readonly Lazy<Dictionary<string, Document>> Documents = new(Load);

    private static Dictionary<string, Document> Load()
    {
        var json = ReadLive(Path.Combine(Root, Fixture));
        Verify(Fixture, json, Digest);
        return JsonSerializer.Deserialize<Dictionary<string, Document>>(json)!;
    }

    private static void Verify(string path, string text, string expected)
    {
        var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(text)));
        if (actual != expected)
            throw new InvalidDataException($"Unexpected OpenSpec content at {path}: {actual}, expected {expected}.");
    }

    internal static string ReadAllText(string path)
    {
        if (Path.GetFileName(path) != "spec.md") return File.ReadAllText(path);
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        return Documents.Value.TryGetValue(relative, out var document)
            ? Reconstruct(relative, document, ReadLive(path))
            : File.ReadAllText(path);
    }

    internal static byte[] ReadAllBytes(string path)
    {
        var relative = Path.GetRelativePath(Root, path).Replace('\\', '/');
        if (!Documents.Value.TryGetValue(relative, out var document)) return File.ReadAllBytes(path);
        var bytes = File.ReadAllBytes(path);
        var live = new System.Text.UTF8Encoding(false, true).GetString(bytes);
        return System.Text.Encoding.UTF8.GetBytes(Reconstruct(relative, document, live));
    }

    private static string ReadLive(string path) =>
        new System.Text.UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)).ReplaceLineEndings("\n");

    private static string Reconstruct(string path, Document document, string live)
    {
        Verify(path, live, document.Current);
        var prior = live;
        foreach (var edit in document.Edits)
        {
            var start = prior.IndexOf("### Requirement: " + edit.Heading + "\n", StringComparison.Ordinal);
            if (start < 0) throw new InvalidDataException($"Missing {edit.Heading} in {path}");
            var body = prior.IndexOf('\n', start) + 1;
            if (edit.Predecessor is not null)
            {
                // A superseded MODIFIED delta now carries its complete successor.
                var length = Requirement(prior, edit.Heading).Length;
                prior = prior[..start] + string.Join('\n', edit.Predecessor) + prior[(start + length)..];
            }
            else
            {
                var scenario = prior.IndexOf(Scope, body, StringComparison.Ordinal);
                if (scenario < 0) throw new InvalidDataException($"Missing scope for {edit.Heading} in {path}");
                var detail = prior.IndexOf(Detail, scenario, StringComparison.Ordinal);
                if (detail < 0) throw new InvalidDataException($"Missing constraints for {edit.Heading} in {path}");
                detail += Detail.Length;
                prior = prior[..(edit.Join == "" ? body : scenario)] + edit.Join + prior[detail..];
            }
        }
        if (path == "openspec/specs/structured-fiber-execution/spec.md")
            prior = prior.Replace(Purpose, OriginalPurpose, StringComparison.Ordinal);
        Verify(path, prior, document.Original);
        return prior;
    }

    internal static void VerifyMigration()
    {
        foreach (var (path, document) in Documents.Value)
        {
            var live = ReadLive(Path.Combine(Root, path));
            var prior = Reconstruct(path, document, live);
            // A retained historical document must never be accepted in place of the live spec.
            Xunit.Assert.Throws<InvalidDataException>(() => Reconstruct(path, document, prior));
            foreach (var edit in document.Edits.Where(e => e.Predecessor is not null))
            {
                var capability = path.Split('/')[4];
                var canonical = File.ReadAllText(Path.Combine(Root, "openspec", "specs", capability, "spec.md"))
                    .ReplaceLineEndings("\n");
                if (Requirement(canonical, edit.Heading) != Requirement(live, edit.Heading))
                    throw new InvalidDataException($"Superseded delta diverged from its approved successor in {path}");
            }
        }
    }

    private static string Requirement(string text, string heading)
    {
        var start = text.IndexOf("### Requirement: " + heading + "\n", StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException($"Missing requirement {heading}");
        var end = System.Text.RegularExpressions.Regex.Match(text[start..], @"\n#{2,3} ");
        return (end.Success ? text.Substring(start, end.Index) : text[start..]).TrimEnd();
    }
}
