using System.Text.Json;
using AwesomeAssertions;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

public sealed class DurableResumeLegacyJsonTests
{
    [Theory]
    [InlineData("structural", false)]
    [InlineData("dynamic", false)]
    [InlineData("structural", true)]
    [InlineData("dynamic", true)]
    public void CapturedOldRuntimeBytes_DecodeThroughTheProductionProviderMetadata(string label, bool pending)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "verification", "tla", "durable-coverage"))) directory = directory.Parent;
        directory.Should().NotBeNull();
        var path = Path.Combine(directory!.FullName, "verification", "tla", "durable-coverage", "fixtures", "D01-legacy", label + (pending ? "-pending-runtime.json" : "-active-runtime.json"));
        var runtime = JsonSerializer.Deserialize(File.ReadAllBytes(path), PostgreSqlJsonSerializerContext.Default.WorkflowRuntimeCheckpointState)!;
        runtime.ActiveWaits.Should().HaveCount(pending ? 0 : 1);
        runtime.PendingResumes.Should().HaveCount(pending ? 1 : 0);
        if (pending)
        {
            var resume = runtime.PendingResumes.Single();
            resume.OriginalOccurredAt.Should().BeNull();
            resume.OriginalCausationEventId.Should().BeNull();
            resume.MatchedAt.Should().Be(new DateTimeOffset(2026, 11, 2, 20, 0, 0, TimeSpan.Zero));
            resume.MatchedEventId.Should().Be(EventId.Create("legacy-" + label + "-E"));
        }
    }
}
