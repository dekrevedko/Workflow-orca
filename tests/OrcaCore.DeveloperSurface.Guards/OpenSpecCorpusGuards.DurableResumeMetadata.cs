using System.Text.Json;
using AwesomeAssertions;

namespace OrcaCore.DeveloperSurface.Guards;

public sealed partial class OpenSpecCorpusGuards
{
    private const string MetadataChange = "repair-durable-resume-metadata";
    private const string MetadataAmendment = "openspec/changes/" + MetadataChange + "/artifacts/amendment.json";
    private const string MetadataAmendmentSha256 = "3fcfe3643b0ee3289684d856fc31d18695f18eafb996b139cdcba95c5093840d";

    private static JsonElement ReadMetadataAmendment(string root)
    {
        var text = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, MetadataAmendment)));
        Sha256(text).Should().Be(MetadataAmendmentSha256);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    internal static string BeforeDurableMetadata(string root, string path, string current)
    {
        var row = ReadMetadataAmendment(root).GetProperty("edits").EnumerateArray()
            .SingleOrDefault(edit => edit.GetProperty("path").GetString() == path);
        if (row.ValueKind == JsonValueKind.Undefined) return current;
        if (Sha256(current) == row.GetProperty("beforeSha256").GetString()) return current;
        if (Sha256(current) != row.GetProperty("afterSha256").GetString()) return current;
        var prior = DagFacadeApprovedHistory.TextAt(root, "f31435adca42d46e9aa6ac12f2d23145ae856fac", path);
        Sha256(prior).Should().Be(row.GetProperty("beforeSha256").GetString());
        var after = prior;
        foreach (var edit in row.GetProperty("replacements").EnumerateArray())
        {
            var before = edit.GetProperty("before").GetString()!;
            after.Split(before, StringSplitOptions.None).Should().HaveCount(2);
            after = after.Replace(before, edit.GetProperty("after").GetString()!, StringComparison.Ordinal);
        }
        after += row.GetProperty("append").GetString();
        after.Should().Be(current, "only the approved D01 document operation set may be projected");
        return prior;
    }

    private static void ValidateDurableMetadataAmendment(string root)
    {
        var amendment = ReadMetadataAmendment(root);
        const string reviewPath = "verification/tla/durable-coverage/D01-astra-design-review.md";
        var review = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, reviewPath)));
        Sha256(review).Should().Be("6561d106907917e8ebd98cdc91544f1ecccd60027ea0c5af20b4732abcf4faf9");
        review.Should().Contain("APPROVE G1 and G2").And.Contain("same-authoring-session");
        foreach (var row in amendment.GetProperty("edits").EnumerateArray())
        {
            var path = row.GetProperty("path").GetString()!;
            var current = NormalizeLineEndings(File.ReadAllText(Path.Combine(root, path)));
            Sha256(current).Should().Be(row.GetProperty("afterSha256").GetString());
            Sha256(BeforeDurableMetadata(root, path, current)).Should().Be(row.GetProperty("beforeSha256").GetString());
        }
        foreach (var pair in new[] { ("deltaPath", "deltaSha256"), ("canonicalPath", "canonicalSha256"), ("oldWriterCapturePath", "oldWriterCaptureSha256") })
            Sha256(NormalizeLineEndings(File.ReadAllText(Path.Combine(root, amendment.GetProperty(pair.Item1).GetString()!))))
                .Should().Be(amendment.GetProperty(pair.Item2).GetString());
        ValidateTaskReference(root, new(MetadataChange, "1.2", CompleteTaskState));
        ValidateTaskReference(root, new(MetadataChange, "1.3", CompleteTaskState));
    }
}
