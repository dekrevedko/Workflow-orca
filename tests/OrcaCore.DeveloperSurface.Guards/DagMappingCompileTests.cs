using System.Diagnostics;
using System.Security;
using AwesomeAssertions;
using OrcaCore.Dag;

namespace OrcaCore.DeveloperSurface.Guards;

[Trait(GuardTraits.Phase, GuardTraits.Phase0)]
[Trait(GuardTraits.Disposition, GuardTraits.Infrastructure)]
public sealed class DagMappingCompileTests
{
    [Theory]
    [InlineData("resultless")]
    [InlineData("wrong-type")]
    [InlineData("valid")]
    public async Task OutputOf_RequiresAResultfulReferenceOfTheRequestedType(string scenario)
    {
        (string expression, string? expectedDiagnostic) = scenario switch
        {
            "resultless" => ("context.OutputOf(resultless)", "CS0411"),
            "wrong-type" => ("context.OutputOf<string>(resultful)", "CS1503"),
            "valid" => ("context.OutputOf(resultful)", null),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "orca-dag-mapping-compile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.Copy(Path.Combine(FixtureDefinitions.RepositoryRoot(), "global.json"), Path.Combine(directory, "global.json"));
            var dagAssembly = SecurityElement.Escape(typeof(DagNodeRef).Assembly.Location);
            var coreAssembly = SecurityElement.Escape(typeof(OrcaCore.DefinitionId).Assembly.Location);
            await File.WriteAllTextAsync(Path.Combine(directory, "Probe.csproj"), $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup>
                    <Reference Include="OrcaCore.Dag"><HintPath>{{dagAssembly}}</HintPath></Reference>
                    <Reference Include="OrcaCore"><HintPath>{{coreAssembly}}</HintPath></Reference>
                  </ItemGroup>
                </Project>
                """, token);
            await File.WriteAllTextAsync(Path.Combine(directory, "Probe.cs"), $$"""
                using OrcaCore.Dag;
                public static class Probe
                {
                    public static object Map(DagNodeInputContext<int> context, DagNodeRef resultless, DagNodeRef<int> resultful)
                        => {{expression}};
                }
                """, token);
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en-US";
            foreach (var argument in new[] { "build", "Probe.csproj", "--nologo", "-v:q" }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(token);
            var errors = process.StandardError.ReadToEndAsync(token);
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            var diagnostics = await output + await errors;
            if (expectedDiagnostic is null)
                process.ExitCode.Should().Be(0, "the resultful control must compile: {0}", diagnostics);
            else
            {
                process.ExitCode.Should().NotBe(0, "{0} must fail to compile", scenario);
                var subject = scenario == "resultless" ? "OutputOf" : "DagNodeRef<string>";
                diagnostics.Should().MatchRegex($@"Probe\.cs\(5,\d+\): error {expectedDiagnostic}:[^\r\n]*{subject}");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
