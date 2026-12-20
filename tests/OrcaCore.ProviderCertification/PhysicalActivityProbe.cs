using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// Inspect the actual persisted physical entry without giving the process
// controller a grant or treating process exit as a return receipt.
public static class PhysicalActivityProbe
{
    public static async Task<bool> HasReturnedAsync(IWorkflowEventStore store, Guid instance, string operation,
        int attempt, CancellationToken token, bool replayReceipt = false)
    {
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
        return await authority.UpdateAuthorityAsync(instance, (row, now) =>
        {
            var activity = Assert.Single(row.Activity.Values);
            var entry = activity.Dispatch;
            Assert.True(entry.Protected);
            Assert.Equal(operation, entry.Operation);
            Assert.Equal(attempt, entry.Attempt);
            Assert.Equal(instance, entry.Grant.Instance);
            if (replayReceipt)
            {
                Assert.True(row.Terminal);
                Assert.NotNull(activity.Returned);
                Assert.False(row.RecordReturn(entry with { Attempt = entry.Attempt + 1 }, now));
                Assert.True(row.RecordReturn(entry, now));
                Assert.Equal(activity, Assert.Single(row.Activity.Values));
            }
            return activity.Returned.HasValue;
        }, token);
    }
}
