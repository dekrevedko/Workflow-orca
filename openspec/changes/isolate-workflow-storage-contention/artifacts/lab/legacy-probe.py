"""Generate real predecessor artifacts from an isolated Testcontainers database."""
import os,sys,subprocess
from pathlib import Path
os.environ["DOTNET_PROCESSOR_COUNT"]="3"
sys.path.insert(0,str(Path.cwd()/"eng/qualification/ContinuationScheduling"))
from compare_grouping import prepare,ROOT
revision="045b4caa9b3997cee86d4e0127555f384087f70f"
out=Path(sys.argv[1]).resolve()
assert not out.is_relative_to(ROOT.resolve())
out.mkdir(parents=True)
prepare(out,revision)
program=out/"Grouping/Program.cs"
src=program.read_text("utf-8-sig")
def capture(name):
    return '''
    await using (var source = new SqlConnection(db!.GetConnectionString()))
    {
        await source.OpenAsync(token);
        await using var read = new SqlCommand($"select payload_json from [{schema}].orcacore_provider_state where state_key='workflow'",source);
        await File.WriteAllTextAsync("''' + name + '''.json",(string)(await read.ExecuteScalarAsync(token))!,token);
    }
'''
src=src.replace("    var handles = await submissions;","    var handles = await submissions;\n"+capture("started")).replace("    await host.StopAsync(token);","    await host.StopAsync(token);\n"+capture("completed"))
program.write_text(src,"utf-8")
subprocess.run(["dotnet","run","--project","Grouping","--no-restore","-c","Release","--","SqlServer","2","grouped"],cwd=out,check=True)
# Inject a test into just the maintenance build in this temporary directory.
probe = """using Microsoft.Data.SqlClient;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Collection(SqlServerCollection.Name)]
public sealed class SqlServerConversionWorkflowProbe(SqlServerContainerFixture database)
{
    [Theory]
    [InlineData("started")]
    [InlineData("completed")]
    public async Task Import(string fixture)
    {
        var token = TestContext.Current.CancellationToken;
        var raw = await File.ReadAllTextAsync(Path.Combine(Environment.GetEnvironmentVariable("ORCA_SOURCE_FIXTURES")!, fixture + ".json"), token);
        var original = LegacyWorkflow.Decode(raw, 100000);
        Assert.True(original.Streams.Count == 2);
        var documents = await database.CreateDocumentsAsync();
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(token);
        var target = new OfflineStore(connection, transaction, SqlServerSchema.QuoteSchema(documents.Schema) + ".");
        var writer = new SqlServerWorkflowRecords(connection, transaction, target.Prefix);
        await writer.ImportAsync(original, token);
        Assert.Equal(32, (await LegacyWorkflow.ReconcileAsync(original, target, token)).Length);
        await transaction.RollbackAsync(token);
    }
}
"""
(out/"PredecessorProbe.cs").write_text(probe,"utf-8")
(out/"source.targets").write_text("""<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'OrcaCore.Providers.SqlServer.Tests'">
    <Compile Include="$(MSBuildThisFileDirectory)PredecessorProbe.cs" />
  </ItemGroup>
</Project>""","utf-8")
os.environ["ORCA_SOURCE_FIXTURES"] = str(out)
subprocess.run(["dotnet","test","tests/OrcaCore.Providers.SqlServer.Tests","-p:DagMaintenance=true",
    "-p:CustomAfterMicrosoftCommonTargets="+str(out/"source.targets"),"--artifacts-path",str(out/"candidate"),
    "-c","Release","--filter","FullyQualifiedName~SqlServerConversionWorkflowProbe"],cwd=ROOT,check=True)
