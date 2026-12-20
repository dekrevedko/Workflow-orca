# PowerShell 7 on Windows x64. Build OrcaCore.Engine.Ephemeral in Release first.
# Work from a single private copy of the three DLLs for every publish.
[CmdletBinding()]
param(
    [string] $Scratch = 'C:\codex_scratch\workflow-orca\contract-implementation\subscriptions-core',
    [string] $PackageCache = (Join-Path $HOME '.nuget\packages')
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..\..')).Path
$bin = Join-Path $repo 'src\OrcaCore.Engine.Ephemeral\bin\Release\net10.0'
$tests = Join-Path $repo 'tests\OrcaCore.Core.Tests\Compilation'
$run = Join-Path $Scratch ([guid]::NewGuid().ToString('N'))
$project = Join-Path $run 'probe'
$refs = Join-Path $run 'refs'
$null = New-Item -ItemType Directory -Force -Path $project, $refs, $env:TEMP
Write-Output "Run $run"
foreach ($name in 'OrcaCore', 'OrcaCore.Core', 'OrcaCore.Engine.Ephemeral') {
    Copy-Item -LiteralPath (Join-Path $bin "$name.dll") -Destination $refs
}
Get-ChildItem -LiteralPath $refs -Filter *.dll | Get-FileHash | ForEach-Object {
    "$($_.Hash) $(Split-Path -Leaf $_.Path)"
} | Tee-Object -FilePath "$run\hashes.txt"

# Compile a standalone public-only application with no implementation assemblies.
$dotnet = Split-Path -Parent (Get-Command dotnet).Source
$version = dotnet --version
$compiler = Join-Path $dotnet "sdk\$version\Roslyn\bincore\csc.dll"
$pack = Get-ChildItem "$dotnet\packs\Microsoft.NETCore.App.Ref" -Directory -Filter '10.0.*' |
    Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
$framework = Get-ChildItem "$($pack.FullName)\ref\net10.0" -Filter *.dll | ForEach-Object { "-reference:$($_.FullName)" }
$options = @('-nologo', '-noconfig', '-target:library', '-warnaserror+', "-out:$run\Consumer.dll",
    "-reference:$refs\OrcaCore.dll", "$tests\SubscriptionConsumer.cs.txt")
dotnet $compiler @framework @options
if ($LASTEXITCODE -ne 0) { throw 'Positive public consumer failed to compile.' }
$failures = dotnet $compiler @framework @options '-define:NEGATIVE' 2>&1
$exit = $LASTEXITCODE
$failures | Set-Content "$run\negative.log"
$actual = foreach ($line in $failures) {
    if ($line -match 'error (CS\d+):') { $Matches[1] }
}
if ($exit -eq 0 -or ($actual -join ' ') -ne 'CS0411 CS0311 CS0315 CS0030 CS0030 CS0266 CS1503 CS1061 CS1061 CS1660') {
    throw "Unexpected compiler diagnostics. Inspect $run\negative.log."
}
Write-Output "SDK $version, public consumer passed and all ten misuses failed as expected"

Copy-Item -LiteralPath "$tests\SubscriptionNativeConsumer.cs.txt" -Destination "$project\Program.cs"
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <PublishAot>true</PublishAot>
    <NuGetAudit>false</NuGetAudit>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <JsonSerializerIsReflectionEnabledByDefault>false</JsonSerializerIsReflectionEnabledByDefault>
  </PropertyGroup>
  <PropertyGroup Condition="'$(Delivery)' == 'true'">
    <AssemblyName>OrcaCore.Engine.Ephemeral.Tests</AssemblyName>
    <DefineConstants>$(DefineConstants);INTERNAL_DELIVERY</DefineConstants>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include="OrcaCore"><HintPath>../refs/OrcaCore.dll</HintPath></Reference>
    <Reference Include="OrcaCore.Core"><HintPath>../refs/OrcaCore.Core.dll</HintPath></Reference>
    <Reference Include="OrcaCore.Engine.Ephemeral"><HintPath>../refs/OrcaCore.Engine.Ephemeral.dll</HintPath></Reference>
    <PackageReference Include="Microsoft.Extensions.DependencyInjection" Version="10.0.9" />
    <PackageReference Include="Microsoft.Extensions.Hosting.Abstractions" Version="10.0.9" />
  </ItemGroup>
</Project>
'@ | Set-Content "$project\Probe.csproj"
dotnet restore "$project\Probe.csproj" --source $PackageCache --disable-build-servers
if ($LASTEXITCODE -ne 0) { throw 'The Native AOT dependencies must be available in the supplied local cache.' }

foreach ($flavor in 'jit', 'trim', 'aot', 'public-aot') {
    $delivery = $flavor -ne 'public-aot'
    $aot = $flavor.EndsWith('aot')
    $trim = $flavor -ne 'jit'
    $output = Join-Path $run $flavor
    $publish = @('publish', "$project\Probe.csproj", '-c', 'Release', '-r', 'win-x64',
        "-p:Delivery=$delivery", "-p:PublishAot=$aot", "-p:PublishTrimmed=$trim",
        '--self-contained', 'true', '-o', $output, '--no-restore', '--disable-build-servers')
    dotnet @publish *> "$run\$flavor.log"
    if ($LASTEXITCODE -ne 0) { throw "Publish failed. Inspect $run\$flavor.log." }
    $exe = if ($delivery) { 'OrcaCore.Engine.Ephemeral.Tests.exe' } else { 'Probe.exe' }
    $result = & (Join-Path $output $exe)
    $exit = $LASTEXITCODE
    $count = if ($delivery) { 2 } else { 0 }
    $expected = "PASS dynamic=$(-not $aot) parked=2 applied=$count following=$count"
    "$flavor $result" | Tee-Object -FilePath "$run\results.txt" -Append
    if ($exit -ne 0 -or $result -ne $expected) { throw "$flavor smoke failed." }
}
