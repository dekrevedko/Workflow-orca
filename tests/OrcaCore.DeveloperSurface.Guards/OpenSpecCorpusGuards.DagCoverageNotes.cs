using System.Text.Json;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private static string BeforeDagCoveragePrereleaseNotes(string root, string path, string current, bool requireCurrent = false)
    {
        if (path != "docs/prerelease-notes.md") return current;
        if (current == NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path))))
            current = OpenSpec24History.BeforeOwnership(path, current);
        current = BeforeProviderWriteLifetimePrereleaseNotes(root, path, current, requireCurrent);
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
    private static string BeforeProviderWriteLifetimePrereleaseNotes(string root, string path, string current, bool requireCurrent)
    {
        const string manifest = "verification/tla/provider-fault-coverage/P04-prerelease-note-successor.json";
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, manifest)));
        Sha256(text).Should().Be("df80a378c9ca2679a6442ae334d4f5c8919a95273ff7c7dc1a5c9d7761a4f835");
        using var document = JsonDocument.Parse(text);
        var row = document.RootElement;
        row.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        row.GetProperty("path").GetString().Should().Be(path);
        row.GetProperty("baseRevision").GetString().Should().Be("cf6de5a436f0ecf72c25ddd6ea37de60bd456022");
        row.GetProperty("beforeSha256").GetString().Should().Be("2fbcb24e34d0c897d8e96a2ed9fd6027b1569252bd9dd4039239c330bdfeee06");
        var after = row.GetProperty("afterSha256").GetString();
        if (requireCurrent) Sha256(current).Should().Be(after,
            "the live SQL failure note must retain its separately reviewed exact prefix");
        if (Sha256(current) != after) return current;
        var prepend = row.GetProperty("prepend").GetString();
        prepend.Should().NotBeNullOrEmpty();
        current.StartsWith(prepend!, StringComparison.Ordinal).Should().BeTrue();
        var prior = current[prepend!.Length..];
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        return prior;
    }

}
