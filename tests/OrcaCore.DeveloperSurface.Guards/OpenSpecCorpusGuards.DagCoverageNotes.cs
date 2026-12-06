using System.Text.Json;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private static string BeforeDagCoveragePrereleaseNotes(string root, string path, string current, bool requireCurrent = false)
    {
        if (path != "docs/prerelease-notes.md") return current;
        const string manifest = "verification/tla/dag-coverage/G06-prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, manifest)));
        Sha256(text).Should().Be("950ebf70d5fb2ee61ac4bb31271e01150d46e432b48c555c068a51d4d75359e0");
        using var document = JsonDocument.Parse(text);
        var row = document.RootElement;
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("path").GetString().Should().Be(path);
        if (requireCurrent) Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString(),
            "the current DAG recovery notes must retain the exact reviewed prefix");
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        current.Should().Be(row.GetProperty("prepend").GetString() + prior,
            "only the exact reviewed DAG recovery note may precede immutable release history");
        return prior;
    }
}
