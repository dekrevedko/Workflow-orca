param(
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [ValidateSet('Load', 'Restore')][string] $Scenario = 'Load',
    [string] $SourceDirectory = (Join-Path $PSScriptRoot '../../..'),
    [switch] $Baseline
)
$ErrorActionPreference = 'Stop'
$Scenario = if ($Scenario -eq 'Restore') { 'Restore' } else { 'Load' }
if ($Baseline -and $Scenario -eq 'Restore') { throw 'Only the ownership protocol supports the rotation drill.' }
$root = (Resolve-Path -LiteralPath $SourceDirectory).Path
$work = (New-Item -ItemType Directory -Path $EvidenceDirectory).FullName
# A source archive can be used to run the same application against an earlier tree.
Copy-Item -LiteralPath "$root/global.json","$PSScriptRoot/Program.cs","$PSScriptRoot/Restore.cs","$PSScriptRoot/../Rc1Operator/RotateRestoredAuthority.sql" -Destination $work
$src = [Security.SecurityElement]::Escape("$root/src")
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$src/OrcaCore.Durable.Hosting/OrcaCore.Durable.Hosting.csproj" />
    <ProjectReference Include="$src/OrcaCore.Providers.PostgreSql/OrcaCore.Providers.PostgreSql.csproj" />
    <PackageReference Include="Microsoft.Extensions.Hosting" Version="10.0.9" />
    <PackageReference Include="Testcontainers.PostgreSql" Version="4.12.0" />
    <PackageReference Include="SSH.NET" Version="2026.0.0" />
  </ItemGroup>
</Project>
"@ | Set-Content "$work/Probe.csproj"
Push-Location -LiteralPath $work
try {
    dotnet build Probe.csproj -c Release -warnaserror --artifacts-path "$work/build" --disable-build-servers *> build.log
    if ($LASTEXITCODE) { throw "Build failed, see $work/build.log" }
    $version = if ($Baseline) { 'baseline' } else { 'candidate' }
    dotnet "$work/build/bin/Probe/release/Probe.dll" $Scenario $version *> run.log
    if ($LASTEXITCODE) { throw "Probe failed, see $work/run.log" }
    $rows = @(Get-Content run.log | Where-Object { $_.StartsWith('OWNER ') } | ForEach-Object { $_.Substring(6) | ConvertFrom-Json })
    $expected = if ($Scenario -eq 'Restore') { 'start drained excluded restored passed' }
                else { 'start idle unrelated pressure hot queue deadline drain cold passed' }
    if (($rows.stage -join ' ') -cne $expected -or $rows[0].data.mode -cne $Scenario -or $rows[0].data.source -cne $version) {
        throw "Incomplete or mismatched qualification evidence for $Scenario"
    }
    ConvertTo-Json -InputObject $rows -Depth 10 | Set-Content result.json
    Write-Output "Verified $Scenario in $work"
} finally { Pop-Location }
