using System.Text.Json;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private static string BeforeDagCoveragePrereleaseNotes(string root, string path, string current, bool requireCurrent = false)
    {
        if (path != "docs/prerelease-notes.md") return current;
        current = BeforeDagCreationTimePrereleaseNotes(root, path, current, requireCurrent);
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

    private static string BeforeDagCreationTimePrereleaseNotes(string root, string path, string current, bool requireCurrent)
    {
        const string manifest = "verification/tla/dag-coverage/G09-prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, manifest)));
        Sha256(text).Should().Be("cb653ab3549e274c9b41232a3ca487385ee43b55b2d99215c0cb237b97a40bee");
        using var document = JsonDocument.Parse(text);
        var row = document.RootElement;
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("path").GetString().Should().Be(path);
        var after = row.GetProperty("afterSha256").GetString();
        if (requireCurrent) Sha256(current).Should().Be(after,
            "the live creation-time note must retain its separately reviewed exact insertion");
        if (Sha256(current) != after) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, row.GetProperty("baseRevision").GetString()!, path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        var anchor = row.GetProperty("anchor").GetString()!;
        prior.Split(anchor, StringSplitOptions.None).Should().HaveCount(2, "the insertion anchor must be unique");
        current.Should().Be(prior.Replace(anchor, anchor + row.GetProperty("insert").GetString(), StringComparison.Ordinal),
            "only the exact reviewed creation-time note may extend the G06 notes");
        return prior;
    }
}
