using System.Text.Json;
using Xunit;

namespace OrcaCore.Core.Tests;

public sealed partial class RepositoryGuardTests
{
    [Fact]
    [Trait("AC", "AC-696")]
    public void PostgreSqlControlEvidence_CoversPairedBarriersAndRotatedPressureRuns()
    {
        var changes = Path.Combine(FindRepoRoot(), "openspec", "changes");
        const string change = "optimize-postgresql-workflow-storage";
        var directory = Path.Combine(changes, change);
        if (!Directory.Exists(directory))
            directory = Assert.Single(Directory.GetDirectories(Path.Combine(changes, "archive"), "*-" + change));
        using var evidence = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(directory, "artifacts", "control-results.json")));
        var runs = evidence.RootElement.EnumerateArray().ToArray();
        Assert.Equal(27, runs.Length);
        string[] pressure = ["control", "history", "pressure"];
        for (var round = 1; round <= 3; round++)
        {
            var cases = runs.Where(run => run.GetProperty("round").GetInt32() == round).ToArray();
            string[] paired = ["authority", "append", "matching", "conflict", "wait-absent", "wait-existing"];
            var expected = paired.Concat(pressure.Skip(round - 1)).Concat(pressure.Take(round - 1));
            Assert.Equal(expected, cases.Select(run => run.GetProperty("name").GetString()));
            foreach (var run in cases)
            {
                Assert.Equal("PostgreSql", run.GetProperty("provider").GetString());
                Assert.Equal("done", run.GetProperty("stage").GetString());
                Assert.True(run.GetProperty("newConnection").GetBoolean());
                Assert.True(run.GetProperty("newProcess").GetBoolean());
                var name = run.GetProperty("name").GetString();
                if (paired.Contains(name))
                {
                    var independent = name is not ("matching" or "conflict");
                    Assert.Equal(independent, run.GetProperty("beforeRelease").GetBoolean());
                    Assert.Equal(independent ? 2 : 1, run.GetProperty("verified").GetInt32());
                    continue;
                }

                Assert.True(run.GetProperty("verified").GetInt32() > 0);
                Assert.Equal(run.GetProperty("heldStreams").GetInt32(), run.GetProperty("staleRejects").GetInt32());
                Assert.NotEmpty(run.GetProperty("tailPlan").EnumerateArray());
                foreach (var path in new[] { "start", "pointTail", "headClaimRelease" })
                {
                    var sample = run.GetProperty(path);
                    Assert.Equal(32, sample.GetProperty("count").GetInt32());
                    Assert.Equal(32, sample.GetProperty("times").GetArrayLength());
                    Assert.True(sample.GetProperty("db").GetProperty("calls").GetInt64() > 0);
                }
            }
        }
    }
}
