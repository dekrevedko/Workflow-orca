param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [string] $PostgreSqlImage = 'postgres:17-alpine'
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$relative = [IO.Path]::GetRelativePath($repo, $output)
if (![IO.Path]::IsPathRooted($relative) -and $relative -ne '..' -and
    !$relative.StartsWith('..' + [IO.Path]::DirectorySeparatorChar, [StringComparison]::Ordinal)) {
    throw 'P06 consumer builds require an evidence directory outside the repository.'
}
if (Test-Path -LiteralPath $output) { throw 'P06 evidence directory already exists.' }
New-Item -ItemType Directory -Path $output | Out-Null
$oldVersion = '0.1.0-preview.4'
$newVersion = '1.0.0-rc.p06'
$candidateCommit = '2bb5e46ce964c5ad7247fdd9de79038a7040ef0b'
$publication = Get-Content -Raw (Join-Path $repo "docs/releases/$oldVersion/published-2026-12-05.json") | ConvertFrom-Json
& (Join-Path $repo 'eng/Test-ReleasePackages.ps1') -Version $newVersion -SourceCommit $candidateCommit -PackageDirectory $feed

$nuget = 'https://api.nuget.org/v3/index.json'
$ids = @('OrcaCore', 'OrcaCore.Core', 'OrcaCore.Dag', 'OrcaCore.Dag.Hosting', 'OrcaCore.Durable.Hosting',
    'OrcaCore.Engine.Durable', 'OrcaCore.Provider.Abstractions', 'OrcaCore.Providers.PostgreSql', 'OrcaCore.Runtime.Protocol')
$files = @(Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object Extension -In '.cs', '.csproj')
$buildInputs = @($files + @(Get-Item -LiteralPath $PSCommandPath))
$buildInputs | ForEach-Object {
    [ordered]@{ file = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() }
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'harness-inputs.json')

function Invoke-Logged([string] $Log, [string] $Command, [string[]] $Arguments) {
    & $Command @Arguments 2>&1 | Out-File -LiteralPath $Log -Encoding utf8
    if ($LASTEXITCODE -ne 0) {
        Get-Content -LiteralPath $Log -Tail 20 | Write-Host
        throw "$Command exited $LASTEXITCODE. See $Log"
    }
}

function Hash([string] $Path) { (Get-FileHash -LiteralPath $Path).Hash.ToLowerInvariant() }

function Build-Consumer([string] $Name, [string] $Version, [string] $Commit, [bool] $Published) {
    $root = Join-Path $output $Name
    $cache = Join-Path $root 'packages'
    New-Item -ItemType Directory -Path $root | Out-Null
    Copy-Item -LiteralPath $files.FullName -Destination $root
    Copy-Item -LiteralPath (Join-Path $repo 'global.json') -Destination $root
    $source = if ($Published) { $nuget } else { $feed }
    $localXml = [Security.SecurityElement]::Escape($feed)
    $config = if ($Published) {
        "<configuration><packageSources><clear /><add key='nuget.org' value='$nuget' /></packageSources></configuration>"
    } else {
        @"
<configuration>
  <packageSources><clear /><add key="private" value="$localXml" /><add key="nuget.org" value="$nuget" /></packageSources>
  <packageSourceMapping>
    <packageSource key="private"><package pattern="OrcaCore" /><package pattern="OrcaCore.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
"@
    }
    $config | Set-Content -LiteralPath (Join-Path $root 'NuGet.Config')
    Push-Location $root
    try {
        $setting = "-p:OrcaPackageVersion=$Version"
        Invoke-Logged (Join-Path $root 'restore.log') 'dotnet' @('restore', 'Cutover.csproj', '--configfile', 'NuGet.Config',
            '--packages', $cache, '--no-http-cache', '--nologo', $setting)
        $assets = Get-Content -Raw -LiteralPath 'obj/project.assets.json' | ConvertFrom-Json
        $closure = @($assets.libraries.PSObject.Properties | Where-Object Name -Match '^OrcaCore(?:\.|/)')
        if (Compare-Object @($ids | ForEach-Object { "$_/$Version" }) @($closure.Name) -CaseSensitive) {
            throw "Unexpected package closure in $Name."
        }
        $assemblyHashes = [ordered]@{}
        $receipts = foreach ($entry in $closure) {
            $id = $entry.Name.Split('/')[0]
            $lower = $id.ToLowerInvariant()
            $folder = Join-Path $cache "$lower/$Version"
            $archive = Join-Path $folder "$lower.$Version.nupkg"
            $metadata = Get-Content -Raw -LiteralPath (Join-Path $folder '.nupkg.metadata') | ConvertFrom-Json
            if ($entry.Value.type -cne 'package' -or $metadata.source -ine $source) { throw "Unexpected restore source for $id." }
            $actual = Hash $archive
            $dll = "lib/net10.0/$id.dll"
            $dllHash = Hash (Join-Path $folder $dll)
            if ($Published) {
                $reference = $publication.packages | Where-Object id -CEq $id
                if ($actual -cne $reference.nugetOrgSignedArchiveSha256 -or
                    $dllHash -cne $reference.dllSha256.PSObject.Properties[$dll].Value) {
                    throw "Published package hash mismatch for $id."
                }
            } elseif ($actual -cne (Hash (Join-Path $feed "$id.$Version.nupkg"))) {
                throw "Private candidate package hash mismatch for $id."
            }
            [xml]$spec = Get-Content -Raw -LiteralPath (Join-Path $folder "$lower.nuspec")
            if ($spec.package.metadata.version -cne $Version -or $spec.package.metadata.repository.commit -cne $Commit) {
                throw "Unexpected source identity for $id."
            }
            $assemblyHashes[$id] = $dllHash
            [ordered]@{ id = $id; version = $Version; source = $source; commit = $Commit; archiveSha256 = $actual; dllSha256 = $dllHash }
        }
        $receipts | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'packages.json')
        Invoke-Logged (Join-Path $root 'build.log') 'dotnet' @('build', 'Cutover.csproj', '-c', 'Release',
            '--no-restore', '--nologo', '-warnaserror', $setting)
        $installed = Join-Path $root 'bin/Release/net10.0'
        $assemblyHashes | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $installed 'expected-assemblies.json')
        Join-Path $installed 'Cutover.dll'
    } finally { Pop-Location }
}

$preview = Build-Consumer 'preview' $oldVersion $publication.sourceCommit $true
$candidate = Build-Consumer 'candidate' $newVersion $candidateCommit $false

$previousPassword = $env:POSTGRES_PASSWORD
$previousAdmin = $env:ORCA_P06_ADMIN
$previousContainer = $env:ORCA_P06_CONTAINER
$container = $null
try {
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
    $create = @('create', '--pull', 'missing', '--label', 'orcacore.qualification=p06', '-p', '127.0.0.1::5432',
        '--cpus', '2', '--memory', '2g', '-e', 'POSTGRES_PASSWORD', $PostgreSqlImage)
    $created = @(& docker @create 2> (Join-Path $output 'docker-create.log'))
    if ($LASTEXITCODE -ne 0 -or $created.Count -ne 1 -or $created[0] -cnotmatch '^[0-9a-f]{64}$') {
        throw 'Could not create the owned PostgreSQL container.'
    }
    $container = $created[0]
    Invoke-Logged (Join-Path $output 'docker-start.log') 'docker' @('start', $container)
    $image = & docker inspect --format '{{.Image}}' $container
    if ($LASTEXITCODE -ne 0 -or $image -cnotmatch '^sha256:[0-9a-f]{64}$') { throw 'Could not identify the PostgreSQL image.' }
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $container pg_isready -h 127.0.0.1 -U postgres *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        Start-Sleep -Seconds 1
    }
    if (!$ready) { throw 'PostgreSQL did not become ready.' }
    $binding = @(& docker port $container 5432/tcp)
    if ($LASTEXITCODE -ne 0 -or $binding.Count -ne 1 -or $binding[0] -notmatch '^127\.0\.0\.1:(\d+)$') {
        throw 'Expected exactly one loopback PostgreSQL port.'
    }
    $env:ORCA_P06_ADMIN = "Host=127.0.0.1;Port=$($Matches[1]);Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
    $env:ORCA_P06_CONTAINER = $container
    $sdk = & dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'Could not identify the .NET SDK.' }
    [ordered]@{ sdk = $sdk; image = $image; platform = [Runtime.InteropServices.RuntimeInformation]::OSDescription
        candidateVersion = $newVersion; candidateCommit = $candidateCommit; previewVersion = $oldVersion
        previewCommit = $publication.sourceCommit } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'environment.json')
    $log = Join-Path $output 'cutover.jsonl'
    Invoke-Logged $log 'dotnet' @($candidate, 'controller', $preview, $candidate)
    $outcomes = @((Get-Content -LiteralPath $log | Where-Object { $_ -clike '{"phase":"cutover-passed",*' }))
    if ($outcomes.Count -ne 1) { throw 'Expected exactly one passing cutover receipt.' }
    Write-Host "P06 passed. Evidence in $output."
} finally {
    $env:POSTGRES_PASSWORD = $previousPassword
    $env:ORCA_P06_ADMIN = $previousAdmin
    $env:ORCA_P06_CONTAINER = $previousContainer
    if ($container) {
        & docker rm -f -v $container *> (Join-Path $output 'docker-remove.log')
        if ($LASTEXITCODE -ne 0) { throw 'Could not remove the owned PostgreSQL fixture.' }
    }
}
