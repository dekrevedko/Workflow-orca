# Replay the published worker-loss scenario with the exact RC1 feed on one isolated server.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [ValidateRange(1,100)][int] $Repetitions = 20,
    [string] $Image = 'postgres:17.10-alpine'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
$version = '1.0.0-rc.1'
$source = '98036f1c81338b7f85e3dc75ba39b5059e559a67'
& "$root/eng/Test-ReleasePackages.ps1" -Version $version -SourceCommit $source -PackageDirectory $feed
$checksums = Get-Content "$root/docs/releases/1.0.0-rc.1/SHA256SUMS"
if (Compare-Object $checksums (Get-Content "$feed/SHA256SUMS") -CaseSensitive) { throw 'Wrong build.' }
$work = (New-Item -ItemType Directory -Path $EvidenceDirectory).FullName
$sample = Join-Path $PSScriptRoot 'PostgreSqlPreview4'
Copy-Item "$sample/*.cs", "$root/global.json" -Destination $work
(Get-Content "$sample/Pilot.csproj" -Raw).Replace('0.1.0-preview.4', $version) | Set-Content "$work/Pilot.csproj"
$escaped = [Security.SecurityElement]::Escape($feed)
@"
<configuration>
  <packageSources><clear/><add key="rc" value="$escaped"/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources>
  <packageSourceMapping>
    <packageSource key="rc"><package pattern="OrcaCore"/><package pattern="OrcaCore.*"/></packageSource>
    <packageSource key="nuget"><package pattern="*"/></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content "$work/NuGet.Config"

$priorPassword = $env:POSTGRES_PASSWORD
$priorConnection = $env:ORCA_PILOT_POSTGRES
$container = $null
Push-Location $work
try {
    dotnet restore Pilot.csproj --configfile NuGet.Config --packages "$work/packages" --no-http-cache > restore.log
    if ($LASTEXITCODE) { throw 'Restore failed.' }
    $archives = @(Get-ChildItem packages -Recurse -File -Filter 'orcacore*.nupkg')
    if ($archives.Count -ne 9) { throw 'Unexpected package closure.' }
    foreach ($archive in $archives) {
        $hash = (Get-FileHash $archive.FullName).Hash
        if ("$hash  $($archive.Name)" -notin $checksums) { throw "Unexpected archive $archive" }
    }
    dotnet build Pilot.csproj --no-restore -c Release -warnaserror > build.log
    if ($LASTEXITCODE) { throw 'Pilot build failed.' }
    $exe = if ($IsWindows) { 'Pilot.exe' } else { 'Pilot' }
    $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N')
    $id = docker create --cpus 4 --memory 2g -p 127.0.0.1::5432 -e POSTGRES_PASSWORD $Image
    if ($LASTEXITCODE -or $id -cnotmatch '^[0-9a-f]{64}$') { throw 'Container creation failed.' }
    $container = $id
    docker start $container | Out-Null
    if ($LASTEXITCODE) { throw 'Container startup failed.' }
    for ($i = 0; $i -lt 90; $i++) {
        docker exec $container pg_isready -h 127.0.0.1 -U postgres *> $null
        if (!$LASTEXITCODE) { break }
        Start-Sleep 1
    }
    if ($LASTEXITCODE) { throw 'PostgreSQL unavailable.' }
    $server = docker exec $container psql -U postgres -Atc 'SHOW server_version'
    if ($LASTEXITCODE -or $server -notmatch '^17\.10\b') { throw 'Expected PostgreSQL 17.10.' }
    $imageId = docker inspect --format '{{.Image}}' $container
    $binding = docker port $container 5432/tcp
    if ($LASTEXITCODE -or $binding -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'Loopback required.' }
    $env:ORCA_PILOT_POSTGRES = "Host=127.0.0.1;Port=$($Matches[1]);Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
    $env:POSTGRES_PASSWORD = $priorPassword
    $start = [Diagnostics.Stopwatch]::StartNew()
    for ($i = 1; $i -le $Repetitions; $i++) {
        $log = "worker-$i.log"
        & "$work/bin/Release/net10.0/$exe" > $log 2>&1
        $ok = $LASTEXITCODE -eq 0 -and @(Get-Content $log | Where-Object { $_ -ceq 'PILOT PASS' }).Count -eq 1
        [ordered]@{ source=$source; image=$imageId; server=$server; trial=$i; elapsedMs=$start.ElapsedMilliseconds; passed=$ok; logSha256=(Get-FileHash $log).Hash } |
            ConvertTo-Json -Compress | Tee-Object -FilePath trials.jsonl -Append
        if (!$ok) { throw "Worker loss trial $i failed. See $work/$log" }
    }
} finally {
    Pop-Location
    $env:ORCA_PILOT_POSTGRES = $priorConnection
    $env:POSTGRES_PASSWORD = $priorPassword
    if ($container) {
        docker rm -f -v $container | Out-Null
        if ($LASTEXITCODE) { throw "Failed to clean up pilot container $container." }
    }
}
