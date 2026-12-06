param(
    [ValidateRange(1, 100)]
    [int] $Repetitions = 3
)

$ErrorActionPreference = 'Stop'
$version = '0.1.0-preview.4'
$source = 'https://api.nuget.org/v3/index.json'
$expectedCommit = '97dcd79ef070f47d37ee8697458a3f59a7706772'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$evidence = Join-Path ([IO.Path]::GetTempPath()) "orcacore-pg-pilot-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $evidence | Out-Null
Write-Host "Pilot evidence: $evidence"
$receipt = Join-Path $evidence 'receipt.txt'
$containerId = $null
$oldPassword = [Environment]::GetEnvironmentVariable('POSTGRES_PASSWORD')
$oldConnection = [Environment]::GetEnvironmentVariable('ORCA_PILOT_POSTGRES')
$clock = [Diagnostics.Stopwatch]::StartNew()

function Write-Receipt([string] $Message) {
    $Message | Tee-Object -FilePath $receipt -Append
}

function Invoke-Logged([string] $Log, [string] $Command, [string[]] $Arguments) {
    & $Command @Arguments 2>&1 | Out-File -LiteralPath $Log -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "$Command failed with exit code $LASTEXITCODE; see $Log" }
}

try {
    $head = (& git -C $repo rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Could not identify repository commit.' }
    Write-Receipt "Repository HEAD: $head"
    Write-Receipt "Published package version: $version; expected source commit: $expectedCommit"
    Write-Receipt "Evidence directory: $evidence"
    Write-Receipt "Host: $([Runtime.InteropServices.RuntimeInformation]::OSDescription) $([Runtime.InteropServices.RuntimeInformation]::OSArchitecture)"
    foreach ($name in @('Invoke-Pilot.ps1', 'Pilot.csproj', 'Program.cs', 'PilotRuntime.cs', 'Worker.cs')) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $name) -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Receipt "Harness $name sha256=$hash"
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Program.cs'), (Join-Path $PSScriptRoot 'PilotRuntime.cs'), (Join-Path $PSScriptRoot 'Worker.cs'), (Join-Path $PSScriptRoot 'Pilot.csproj'), (Join-Path $repo 'global.json') -Destination $evidence
    @'
<?xml version="1.0" encoding="utf-8"?>
<configuration><packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources></configuration>
'@ | Set-Content -LiteralPath (Join-Path $evidence 'NuGet.Config') -Encoding utf8NoBOM
    $packages = Join-Path $evidence 'packages'
    Push-Location $evidence
    try {
        $sdk = & dotnet --version
        if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the pinned .NET SDK.' }
        Write-Receipt "SDK: $sdk"
        Invoke-Logged (Join-Path $evidence 'restore.log') 'dotnet' @('restore', 'Pilot.csproj', '--configfile', 'NuGet.Config', '--packages', $packages, '--no-http-cache', '--nologo')
        $assets = Get-Content -Raw -LiteralPath (Join-Path $evidence 'obj/project.assets.json') | ConvertFrom-Json
        $orca = @($assets.libraries.PSObject.Properties | Where-Object { $_.Name -match '^OrcaCore(?:\.|/)' })
        $expectedPackages = @(
            'OrcaCore', 'OrcaCore.Core', 'OrcaCore.Dag', 'OrcaCore.Dag.Hosting',
            'OrcaCore.Durable.Hosting', 'OrcaCore.Engine.Durable', 'OrcaCore.Provider.Abstractions',
            'OrcaCore.Providers.PostgreSql', 'OrcaCore.Runtime.Protocol'
        ) | ForEach-Object { "$_/$version" }
        if (Compare-Object $expectedPackages @($orca.Name) -CaseSensitive) {
            throw 'The restored OrcaCore closure differs from the nine expected package identities.'
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        foreach ($entry in $orca) {
            $parts = $entry.Name -split '/', 2
            if ($parts.Count -ne 2 -or $parts[1] -cne $version -or $entry.Value.type -cne 'package') { throw "Unexpected OrcaCore library: $($entry.Name)" }
            $id = $parts[0].ToLowerInvariant()
            $dir = Join-Path $packages "$id/$version"
            $metadata = Get-Content -Raw -LiteralPath (Join-Path $dir '.nupkg.metadata') | ConvertFrom-Json
            if ($metadata.source -ine $source) { throw "Unexpected package source for $($parts[0])." }
            $archive = Join-Path $dir "$id.$version.nupkg"
            $zip = [IO.Compression.ZipFile]::OpenRead($archive)
            try {
                $nuspecs = @($zip.Entries | Where-Object { $_.FullName -match '^[^/]+\.nuspec$' })
                if ($nuspecs.Count -ne 1 -or @($zip.Entries | Where-Object FullName -CEQ '.signature.p7s').Count -ne 1) { throw "Missing nuspec or package signature: $($parts[0])" }
                $reader = [IO.StreamReader]::new($nuspecs[0].Open())
                try { [xml] $nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
                $repository = $nuspec.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']/*[local-name()='repository']")
                if ($null -eq $repository -or $repository.GetAttribute('commit') -cne $expectedCommit) { throw "Unexpected repository commit for $($parts[0])." }
            } finally { $zip.Dispose() }
            $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
            Write-Receipt "Package $($entry.Name) source=$($metadata.source) commit=$expectedCommit sha256=$hash signature=present"
        }
        Invoke-Logged (Join-Path $evidence 'build.log') 'dotnet' @('build', 'Pilot.csproj', '-c', 'Release', '--no-restore', '--nologo', '-warnaserror')
        Write-Receipt "Restore and build elapsed: $($clock.Elapsed)"

        $name = "orcacore-pilot-$([guid]::NewGuid().ToString('N'))"
        $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
        $created = @(& docker create --pull missing --name $name -p '127.0.0.1::5432' -e POSTGRES_PASSWORD postgres:17-alpine 2> (Join-Path $evidence 'docker-create.log'))
        if ($LASTEXITCODE -ne 0 -or $created.Count -ne 1 -or "$($created[0])" -notmatch '^[0-9a-f]{64}$') { throw 'Docker container creation failed.' }
        $containerId = "$($created[0])"
        Invoke-Logged (Join-Path $evidence 'docker-start.log') 'docker' @('start', $containerId)
        $imageId = (& docker inspect --format '{{.Image}}' $containerId).Trim()
        if ($LASTEXITCODE -ne 0 -or $imageId -notmatch '^sha256:[0-9a-f]{64}$') { throw 'Could not determine container image ID.' }
        Write-Receipt "Container: $containerId image=$imageId"
        $ready = $false
        for ($attempt = 0; $attempt -lt 90; $attempt++) {
            & docker exec $containerId pg_isready -h 127.0.0.1 -U postgres *> $null
            if ($LASTEXITCODE -eq 0) { $ready = $true; break }
            Start-Sleep -Seconds 1
        }
        if (-not $ready) { throw 'PostgreSQL did not become ready within 90 seconds.' }
        $serverVersion = (& docker exec $containerId psql -U postgres -d postgres -Atc 'SHOW server_version').Trim()
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($serverVersion)) { throw 'Could not determine PostgreSQL server version.' }
        $binding = @(& docker port $containerId 5432/tcp)
        if ($LASTEXITCODE -ne 0 -or $binding.Count -ne 1 -or $binding[0] -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Unexpected PostgreSQL port binding.' }
        $port = $Matches[1]
        Write-Receipt "PostgreSQL server version: $serverVersion; loopback port: $port"
        $env:ORCA_PILOT_POSTGRES = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
        $output = Join-Path $evidence 'bin/Release/net10.0'
        for ($run = 1; $run -le $Repetitions; $run++) {
            $runDir = Join-Path $evidence "run-$run"
            New-Item -ItemType Directory -Path $runDir | Out-Null
            Copy-Item -Path (Join-Path $output '*') -Destination $runDir -Recurse
            $exe = if ($IsWindows) { 'Pilot.exe' } else { 'Pilot' }
            $app = Join-Path $runDir $exe
            if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "Missing apphost: $app" }
            $runClock = [Diagnostics.Stopwatch]::StartNew()
            $log = Join-Path $evidence "run-$run.log"
            Invoke-Logged $log $app @()
            $passes = @(Get-Content -LiteralPath $log | Where-Object { $_ -ceq 'PILOT PASS' })
            if ($passes.Count -ne 1) { throw "Run $run did not emit exactly one PILOT PASS; see $log" }
            Write-Receipt "Run $run passed in $($runClock.Elapsed); log=$log"
        }
        Write-Receipt "All $Repetitions pilot runs passed; total elapsed: $($clock.Elapsed)"
    } finally { Pop-Location }
} finally {
    [Environment]::SetEnvironmentVariable('ORCA_PILOT_POSTGRES', $oldConnection)
    [Environment]::SetEnvironmentVariable('POSTGRES_PASSWORD', $oldPassword)
    if ($containerId) {
        & docker rm -f -v $containerId *> (Join-Path $evidence 'docker-remove.log')
        if ($LASTEXITCODE -ne 0) { throw "Failed to remove owned container $containerId; see $evidence" }
        Write-Receipt "Removed owned container: $containerId"
    }
}
