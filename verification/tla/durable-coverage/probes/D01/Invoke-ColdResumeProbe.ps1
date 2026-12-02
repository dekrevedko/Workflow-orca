[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('PostgreSQL','SQLServer')][string]$Provider,
    [Parameter(Mandatory)][ValidateSet('dynamic','buffered')][string]$Scenario,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../../../..')).Path
$output = [IO.Path]::GetFullPath($OutputDirectory, $repo)
if (Test-Path -LiteralPath $output) { throw 'Cold-process evidence requires a fresh output directory and schema.' }
if ([string]::IsNullOrWhiteSpace($env:ORCACORE_D01_CONNECTION)) { throw 'Set ORCACORE_D01_CONNECTION for a disposable provider database. It is never retained in evidence.' }
$schema = 'd01_' + [IO.Path]::GetFileName($output).Replace('-','_').ToLowerInvariant()
if ($schema -cnotmatch '^[a-z0-9_]{1,63}$') { throw 'Output leaf must produce a provider schema of at most63 ASCII letters/digits/underscores.' }
$source = (& git -C $repo rev-parse HEAD).Trim()
$tree = (& git -C $repo rev-parse 'HEAD^{tree}').Trim()
Import-Module (Join-Path $repo 'scripts/verification/EphemeralQualification.psm1') -Force
$dirty = @(& git -C $repo status --porcelain=v1 --untracked-files=all)
if ($dirty.Count -ne 0) { throw 'Freeze all tracked source before cold-provider qualification.' }
New-Item -ItemType Directory -Path $output | Out-Null
$scratch = Join-Path $repo ('.codex-run/d01-cold-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$probe = Join-Path $PSScriptRoot 'Program.cs.txt'
Copy-Item -LiteralPath $probe -Destination (Join-Path $scratch 'Program.cs')
$references = @('src/OrcaCore.Engine.Durable/OrcaCore.Engine.Durable.csproj','src/OrcaCore.Durable.Hosting/OrcaCore.Durable.Hosting.csproj','src/OrcaCore.Providers.PostgreSql/OrcaCore.Providers.PostgreSql.csproj','src/OrcaCore.Providers.SqlServer/OrcaCore.Providers.SqlServer.csproj')
$xml = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><AssemblyName>OrcaCore.Engine.Durable.Tests</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.Extensions.DependencyInjection" />'
foreach ($path in $references) { $xml += '<ProjectReference Include="' + [Security.SecurityElement]::Escape((Join-Path $repo $path)) + '" />' }
$xml += '</ItemGroup></Project>'
$project = Join-Path $scratch 'ColdWorker.csproj'
[IO.File]::WriteAllText($project, $xml, [Text.UTF8Encoding]::new($false))
$commands = @()
& dotnet build $project -c Release -warnaserror --nologo *> (Join-Path $output 'build.log')
$code = $LASTEXITCODE
$commands += [ordered]@{stage='build';exitCode=$code}
if ($code -ne 0) { throw 'Cold worker build failed; see build.log.' }
$dll = Join-Path $scratch 'bin/Release/net10.0/OrcaCore.Engine.Durable.Tests.dll'
# The provider owns tables/migrations. PostgreSQL requires the namespace supplied
# in its public options to exist; this test bootstrap creates only its fresh schema.
foreach ($stage in @('initialize','seed','admit','read')) {
    if ($stage -ceq 'admit' -and $Scenario -ceq 'dynamic') {
        $prior = $env:ORCACORE_D01_CHALLENGE_PREWARM
        try {
            $env:ORCACORE_D01_CHALLENGE_PREWARM = '1'
            $negativeLog = Join-Path $output 'prewarm-control.log'
            $negative = Invoke-EphemeralNative 'dotnet' @($dll, 'admit', $Provider, $Scenario, $output) $repo $negativeLog 120
        }
        finally { $env:ORCACORE_D01_CHALLENGE_PREWARM = $prior }
        if ($negative -eq 0 -or [IO.File]::ReadAllText($negativeLog) -notmatch 'D01.DescriptorPrewarm: dynamic recovery must start before any awaited descriptor construction') { throw 'Counterfeit descriptor-prewarm control missed its exact assertion.' }
        $commands += [ordered]@{stage='prewarm-control';exitCode=$negative;expectedAssertion='D01.DescriptorPrewarm'}
    }
    $code = Invoke-EphemeralNative 'dotnet' @($dll, $stage, $Provider, $Scenario, $output) $repo (Join-Path $output "$stage.log") 180
    $commands += [ordered]@{stage=$stage;exitCode=$code}
    $commands | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $output 'native.json') -Encoding utf8NoBOM
    if ($code -ne 0) { throw "Cold stage $stage failed; see retained log." }
}
$rows = @('seed','admit','read') | ForEach-Object {
    $raw = [IO.File]::ReadAllText((Join-Path $output "$_.json"))
    $row = $raw | ConvertFrom-Json
    $document = [System.Text.Json.JsonDocument]::Parse($raw)
    try { $row.expectedOccurredAt = $document.RootElement.GetProperty('expectedOccurredAt').GetString() }
    finally { $document.Dispose() }
    $row
}
$stages = @('seed','admit','read')
$expectedScenario = if ($Scenario -ceq 'dynamic') { 'active-dynamic-typed' } else { 'buffered-structural-typed' }
$expectedAssembly = if ($Provider -ceq 'PostgreSQL') { 'OrcaCore.Providers.PostgreSql' } else { 'OrcaCore.Providers.SqlServer' }
$workerHash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant()
for ($index=0; $index -lt 3; $index++) {
    if ($rows[$index].stage -cne $stages[$index] -or $rows[$index].scenario -cne $expectedScenario -or $rows[$index].workerAssemblySha256 -cne $workerHash -or $rows[$index].providerAssemblyName -cne $expectedAssembly) { throw 'Stage/scenario/loaded worker or provider identity differs.' }
}
if ($rows[0].consumerCalls -ne 0 -or $rows[1].consumerCalls -ne 0 -or $rows[2].consumerCalls -ne 1) { throw 'Physical consumer entry count differs from0/0/1.' }
if ($Scenario -ceq 'dynamic' -and ($rows[1].descriptorCreations -ne 0 -or $rows[2].descriptorCreationsAtConsumerEntry -ne 0)) { throw 'Dynamic recovery was incidentally primed with the descriptor.' }
if (@($rows.processId | Sort-Object -Unique).Count -ne 3) { throw 'Each stage requires a distinct actual process.' }
foreach ($field in @('definitionId','instanceId','assemblySha256','providerAssemblySha256','providerAssemblyVersion','providerInformationalVersion','runtimeInformationalVersion','expectedEvent','expectedCause','expectedOccurredAt','expectedPayload')) {
    if (@($rows | ForEach-Object { $_.$field } | Sort-Object -Unique).Count -ne 1) { throw "Cold stage identity differs: $field" }
}
if (@($rows | Where-Object { !$_.success -or $_.providerName -cne $Provider -or $_.schema -cne $schema }).Count -ne 0) { throw 'Unknown or unsuccessful provider row.' }
if ($rows[0].consumedBodies -ne 0 -or $rows[1].consumedBodies -ne 0 -or $rows[1].pending -ne 1 -or $rows[2].consumedBodies -ne 1 -or $rows[2].followingBodies -ne 1 -or $rows[2].pending -ne 0) { throw 'Missing actual pre-consumption/cold-body boundaries.' }
$after = @(& git -C $repo status --porcelain=v1 --untracked-files=all)
if ((& git -C $repo rev-parse HEAD).Trim() -cne $source -or ($dirty -join "`n") -cne ($after -join "`n")) { throw 'Source changed during provider evidence.' }
$hashes = @($references | ForEach-Object { [ordered]@{path=$_;sha256=(Get-FileHash -LiteralPath (Join-Path $repo $_) -Algorithm SHA256).Hash.ToLowerInvariant()} })
[ordered]@{status='passed';provider=$Provider;scenario=$Scenario;sourceRevision=$source;sourceTree=$tree;initialDirtyStatus=$dirty;probeSha256=(Get-FileHash -LiteralPath $probe -Algorithm SHA256).Hash.ToLowerInvariant();workerSha256=(Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant();commands=$commands;rows=$rows;projectInputs=$hashes;scope='Public callback ingress and real provider persistence; internal one-command driver controls checkpoint cuts. Three process identities, not a clean-package consumer or mixed-version/native/hosted claim.'} | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $output 'qualification.json') -Encoding utf8NoBOM
Write-Output "$Provider ${Scenario}: three-process durable metadata qualification passed."
