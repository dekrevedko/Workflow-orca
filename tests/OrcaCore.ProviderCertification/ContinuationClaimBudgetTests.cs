using System.Text.Json;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class ContinuationClaimBudgetTests
{
    private static OutboxClaimRequest Request(int maxCount, int workers, int extras, int perInstance) =>
        new(maxCount, default, TimeSpan.FromMinutes(5))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
            Capabilities = new(Guid.NewGuid(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), new HashSet<string>()),
            Grouping = new(workers, extras, perInstance)
        };

    [Fact]
    public void OnlyWorkerContinuationRequestsCanGroup()
    {
        var valid = Request(3, 1, 2, 3);
        valid.Grouping!.Validate(valid);
        foreach (var invalid in new[]
        {
            valid with { Capabilities = null },
            valid with { KindSelector = null },
            valid with { KindSelector = OutboxKindSelector.Excluding(OutboxKinds.WorkflowEvent) },
            valid with { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue, "other") },
            valid with { MaxCount = 4 },
            Request(1, 0, 1, 1), Request(1, 1, -1, 1), Request(2, 1, 1, 1),
            Request(1, 1, 1, 2), Request(3, 4, 0, 1)
        })
            Assert.Throws<ArgumentException>(() => invalid.Grouping!.Validate(invalid));
        var extreme = Request(int.MaxValue, int.MaxValue - 1, 1, int.MaxValue);
        extreme.Grouping!.Validate(extreme);
    }

    [Fact]
    public void RoundsPreserveHeadsAndExcludeLegacyDuplicates()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        static OutboxWrite Write(Guid? target) => new(OutboxRecordId.New(), OutboxKinds.Continue, []) { WorkerInstanceId = target };
        (Guid Id, OutboxWrite Row)[] rows =
        [
            (a, Write(a)), (a, Write(a)), (a, Write(a)), (a, Write(a)),
            (b, Write(null)), (b, Write(b)), (c, Write(c)), (c, Write(c)), (d, Write(d))
        ];
        var select = new ContinuationClaimBudget(3, 3, 3);
        var records = select.Select(rows, x => x.Id, x => x.Row, 6);
        Assert.Equal([a, b, c, a, c, a], records.Select(x => x.Id).ToArray());
        Assert.Null(records[1].Row.WorkerInstanceId);
        var fewerKeys = new ContinuationClaimBudget(4, 1, 4);
        var shortBatch = fewerKeys.Select(rows.Take(4), x => x.Id, x => x.Row, 5);
        Assert.Equal(2, shortBatch.Count);
        var huge = new ContinuationClaimBudget(int.MaxValue, 0, int.MaxValue);
        Assert.Single(huge.Select(rows.Take(4), x => x.Id, x => x.Row, int.MaxValue));
    }

    [Fact]
    public void TransientMetadataIsAbsentFromDurableJson()
    {
        var write = new OutboxWrite(OutboxRecordId.New(), OutboxKinds.Continue, [1]);
        Assert.Equal(JsonSerializer.Serialize(write), JsonSerializer.Serialize(write with { ClaimedStreamId = Guid.NewGuid() }));
        var request = Request(3, 1, 2, 3);
        Assert.DoesNotContain("Grouping", JsonSerializer.Serialize(request));
    }
}
