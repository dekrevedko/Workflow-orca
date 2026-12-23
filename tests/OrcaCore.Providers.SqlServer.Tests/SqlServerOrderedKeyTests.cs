using OrcaCore.Providers.SqlServer.Internal;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

public sealed class SqlServerOrderedKeyTests
{
    [Fact]
    public void RememberedOccurrencesKeepTheirOriginalKeysAndNewOccurrencesUseVersionSeven()
    {
        var keys = new WorkflowRecord.OrderedKeys();
        const string original = "4911ca16-dcab-46d9-9e2c-e98dd8d496d0";
        const string dispatch = "c2ded270-ee92-41cb-b386-19815c2844b7";
        var retained = new string('a', 4);
        keys.Remember(retained, original);
        keys.RememberDispatch(dispatch);

        var equalValue = new string('a', 4);
        var newRow = Guid.ParseExact(keys.For(equalValue), "D");
        var newDispatch = Guid.ParseExact(keys.Dispatch(1), "D");
        Assert.Equal(7, newRow.Version);
        Assert.Equal(7, newDispatch.Version);
        Assert.NotEqual(newRow, newDispatch);
        Assert.Equal(original, keys.For(retained));
        Assert.Equal(dispatch, keys.Dispatch(0));
    }
}
