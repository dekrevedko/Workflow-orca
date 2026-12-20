# Verify pinned package bytes before adapting their filenames for the Phase 0 API reader.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [switch] $Optimized,
    [switch] $Rebuild,
    [ValidateSet('1.0.0-rc.1', '1.0.0-rc.2', '1.0.0', IgnoreCase = $false)][string] $Version = '1.0.0-rc.1',
    [string] $ReleaseRecordDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
if ($Version -cne '1.0.0-rc.1') {
    if ($Optimized -or $Rebuild -or [string]::IsNullOrWhiteSpace($ReleaseRecordDirectory)) {
        throw "Version $Version requires -ReleaseRecordDirectory without RC1 build selectors."
    }
    $record = (Resolve-Path -LiteralPath $ReleaseRecordDirectory).Path
} else {
    if ($ReleaseRecordDirectory) { throw 'RC1 qualification uses the checked-in build record.' }
    if ($Optimized -and $Rebuild) { throw 'Select a single RC1 build.' }
    $record = "$root/docs/releases/1.0.0-rc.1"
    if ($Rebuild) { $record += '/rebuild' }
    if ($Optimized) { $record += '/optimized' }
}
$source = (Get-Content -LiteralPath "$record/build.json" -Raw | ConvertFrom-Json).source
if ($source -isnot [string] -or $source -cnotmatch '\A[0-9a-f]{40}\z') { throw 'The build record must specify an exact source commit.' }
$guards = Join-Path $root 'tests/OrcaCore.DeveloperSurface.Guards'
$fixtures = Join-Path $guards 'Fixtures'
$releaseLabel = if ($Version -ceq '1.0.0-rc.1') { 'RC1' } else { $Version }
& git -C $root diff --exit-code $source -- tests/OrcaCore.DeveloperSurface.Guards/Fixtures/PublicApi/v1 tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json
if ($LASTEXITCODE) { throw "$releaseLabel declarations changed since the candidate source." }
$manifest = Get-Content -Raw (Join-Path $fixtures 'v1-public-contract.json') | ConvertFrom-Json
& (Join-Path $root 'eng/Test-ReleasePackages.ps1') -Version $Version -SourceCommit $source -PackageDirectory $feed
$approved = "$record/SHA256SUMS"
$expectedLines = Get-Content -LiteralPath $approved
$actualLines = Get-Content -LiteralPath (Join-Path $feed 'SHA256SUMS')
if (($expectedLines -join [char]10) -cne ($actualLines -join [char]10)) {
    throw "These packages differ from the recorded $releaseLabel build."
}
$evidence = (New-Item -ItemType Directory -Path $EvidenceDirectory).FullName
$aliases = (New-Item -ItemType Directory -Path (Join-Path $evidence 'api-input')).FullName
foreach ($package in $manifest.packages) {
    $path = Join-Path $feed "$($package.id).$Version.nupkg"
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry("$($package.id).nuspec").Open())
        try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $groups = @($spec.package.metadata.dependencies.group)
        if ($groups.Count -ne 1 -or $groups[0].targetFramework -cne 'net10.0') {
            throw "Unexpected framework group in $path"
        }
        $edges = @($groups[0].dependency | Where-Object { $_.id -like 'OrcaCore*' })
        $actual = @($edges | ForEach-Object { "$($_.id)@$($_.version)" } | Sort-Object)
        $expected = @($package.dependencies | ForEach-Object { "$_@$Version" } | Sort-Object)
        if (($actual -join ',') -cne ($expected -join ',')) {
            throw "Unexpected dependencies in $path ($actual)"
        }
    } finally {
        $zip.Dispose()
    }
    $alias = Join-Path $aliases "$($package.id).$($manifest.packageVersion).nupkg"
    Copy-Item -LiteralPath $path -Destination $alias
    if ((Get-FileHash $path).Hash -ne (Get-FileHash $alias).Hash) { throw "Copy differs for $path" }
}

$previous = $env:ORCACORE_PUBLIC_API_PACKAGE_FEED
try {
    $env:ORCACORE_PUBLIC_API_PACKAGE_FEED = $aliases
    dotnet test $guards -c Release --filter 'FullyQualifiedName~EveryTargetAssembly_MatchesTheApprovedExactPublicApiBaseline' --logger 'trx;LogFileName=public-api.trx' --results-directory $evidence
    if ($LASTEXITCODE) { throw 'Compiled package API verification failed.' }
    [xml]$report = Get-Content -Raw (Join-Path $evidence 'public-api.trx')
    if ($report.TestRun.ResultSummary.Counters.passed -ne '1') { throw 'The exact API check did not pass once.' }
} finally {
    $env:ORCACORE_PUBLIC_API_PACKAGE_FEED = $previous
}
Write-Output "Verified $releaseLabel package hashes, source, dependency graph and compiled API."
