param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory,
    [Parameter(Mandatory)]
    [ValidatePattern('\A(?:1\.0\.0|\d+\.\d+\.\d+-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)\z')]
    [string] $Version,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $SourceCommit,
    [string] $EvidenceRoot = [IO.Path]::GetTempPath(),
    [ValidateRange(1, 1000)]
    [int] $Batches = 1,
    [ValidateRange(0, 720)]
    [int] $SoakMinutes = 0,
    [ValidateSet('Document', 'Ephemeral', 'Durable', 'Dag', IgnoreCase = $false)]
    [string] $Scenario = 'Document',
    [switch] $LoadProfile
)

$ErrorActionPreference = 'Stop'
if ($LoadProfile -and ($Scenario -eq 'Document' -or $SoakMinutes -ne 0 -or $Batches -lt 8)) {
    throw 'LoadProfile requires Ephemeral, Durable or Dag, at least 8 batches and zero soak minutes.'
}
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
& (Join-Path $repo 'eng/Test-ReleasePackages.ps1') -Version $Version -SourceCommit $SourceCommit -PackageDirectory $feed
$evidence = Join-Path $EvidenceRoot "business-$([guid]::NewGuid().ToString('N').Substring(0, 12))"
New-Item -ItemType Directory -Path $evidence | Out-Null
Write-Host "Pilot evidence $evidence"
$receipt = Join-Path $evidence 'receipt.txt'

function Write-Receipt([string] $Message) {
    $Message | Tee-Object -FilePath $receipt -Append
}

function Invoke-Logged([string] $Log, [string] $Command, [string[]] $Arguments) {
    & $Command @Arguments 2>&1 | Out-File -LiteralPath $Log -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "$Command exited $LASTEXITCODE. See $Log" }
}

$sample = Join-Path $repo 'samples/OrcaCore.BusinessWorkflows'
$files = @(Get-ChildItem -LiteralPath $sample -File -Filter '*.cs') + @(Get-Item -LiteralPath (Join-Path $PSScriptRoot 'Pilot.csproj'))
Write-Receipt "Host $([Runtime.InteropServices.RuntimeInformation]::OSDescription) $([Runtime.InteropServices.RuntimeInformation]::OSArchitecture)"
Write-Receipt "Logical CPUs $([Environment]::ProcessorCount)"
if ($IsWindows) {
    $cpu = (Get-CimInstance Win32_Processor).Name -join ', '
    $windows = Get-CimInstance Win32_OperatingSystem
    Write-Receipt "Platform $($windows.Caption). CPU $cpu. Physical memory KiB $($windows.TotalVisibleMemorySize). Free KiB $($windows.FreePhysicalMemory)."
} elseif (Test-Path -LiteralPath '/proc/meminfo') {
    $cpu = (Select-String -LiteralPath '/proc/cpuinfo' -Pattern '^model name' | Select-Object -First 1).Line
    $memory = (Select-String -LiteralPath '/proc/meminfo' -Pattern '^Mem(Total|Available):').Line -join ' '
    Write-Receipt "CPU $cpu. $memory"
}
Write-Receipt "Package $Version source $SourceCommit"
foreach ($file in @($files) + @(Get-Item -LiteralPath $PSCommandPath)) {
    Write-Receipt "Harness $($file.Name) sha256=$((Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant())"
}
Copy-Item -LiteralPath $files.FullName -Destination $evidence
Copy-Item -LiteralPath (Join-Path $repo 'global.json') -Destination $evidence
$feedXml = [Security.SecurityElement]::Escape($feed)
@"
<configuration>
  <packageSources><clear /><add key="candidate" value="$feedXml" /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="OrcaCore" /><package pattern="OrcaCore.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $evidence 'NuGet.Config') -Encoding utf8NoBOM
$packages = Join-Path $evidence 'packages'
$checksums = Get-Content -LiteralPath (Join-Path $feed 'SHA256SUMS')
$setting = "-p:OrcaPackageVersion=$Version"

Push-Location $evidence
try {
    $sdk = & dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the pinned SDK.' }
    Write-Receipt "SDK $sdk"
    Invoke-Logged (Join-Path $evidence 'restore.log') 'dotnet' @('restore', 'Pilot.csproj', '--configfile', 'NuGet.Config',
        '--packages', $packages, '--no-http-cache', '--nologo', $setting)
    $assets = Get-Content -Raw -LiteralPath 'obj/project.assets.json' | ConvertFrom-Json
    $orca = @($assets.libraries.PSObject.Properties | Where-Object Name -Match '^OrcaCore(?:\.|/)')
    $closure = @('OrcaCore', 'OrcaCore.Core', 'OrcaCore.Engine.Ephemeral',
        'OrcaCore.Dag', 'OrcaCore.Dag.Hosting', 'OrcaCore.Durable.Hosting', 'OrcaCore.Engine.Durable',
        'OrcaCore.Provider.Abstractions', 'OrcaCore.Providers.PostgreSql', 'OrcaCore.Runtime.Protocol')
    if (Compare-Object @($closure | ForEach-Object { "$_/$Version" }) @($orca.Name) -CaseSensitive) {
        throw 'The pilot restored a different OrcaCore package closure.'
    }
    foreach ($entry in $orca) {
        $name = $entry.Name.Split('/')[0]
        $id = $name.ToLowerInvariant()
        $folder = Join-Path $packages "$id/$Version"
        $archive = Join-Path $folder "$id.$Version.nupkg"
        $metadata = Get-Content -Raw -LiteralPath (Join-Path $folder '.nupkg.metadata') | ConvertFrom-Json
        $hash = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
        if ($entry.Value.type -cne 'package' -or $metadata.source -ine $feed -or "$hash  $name.$Version.nupkg" -cnotin $checksums) {
            throw "Restored archive identity mismatch for $name."
        }
        Write-Receipt "Restored $($entry.Name) sha256=$hash"
    }
    Invoke-Logged (Join-Path $evidence 'build.log') 'dotnet' @('build', 'Pilot.csproj', '-c', 'Release', '--no-restore', '--nologo', '-warnaserror', $setting)
    $appName = if ($IsWindows) { 'Pilot.exe' } else { 'Pilot' }
    $app = Join-Path $evidence "bin/Release/net10.0/$appName"
    Write-Receipt "Scenario $Scenario"
    Write-Receipt "Minimum batches $Batches"
    Write-Receipt "Minimum sustained load minutes $SoakMinutes"
    $arguments = @($Scenario, "$Batches", "$SoakMinutes")
    if ($LoadProfile) {
        Write-Receipt "Closed-loop load profile"
        $arguments += 'load'
    }
    Invoke-Logged "run.log" $app $arguments
    Write-Receipt "Finished business workflow run."
} finally { Pop-Location }
