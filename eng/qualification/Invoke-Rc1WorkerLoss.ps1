# Replay the worker-loss scenario or operator drill with a pinned feed on an isolated server.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PackageDirectory,
    [Parameter(Mandatory)][string] $EvidenceDirectory,
    [ValidateRange(1,100)][int] $Repetitions = 20,
    [switch] $OperatorDrill,
    [switch] $LocalAlerts,
    [switch] $Optimized,
    [switch] $Rebuild,
    [string] $Image = 'postgres:17.10-alpine',
    [ValidateSet('1.0.0-rc.1', '1.0.0-rc.2', '1.0.0', IgnoreCase = $false)][string] $Version = '1.0.0-rc.1',
    [string] $ReleaseRecordDirectory
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
if ($LocalAlerts -and !($OperatorDrill -and ($Optimized -or $Version -cne '1.0.0-rc.1'))) {
    throw 'Local alerts require the optimized RC1, RC2 or stable operator drill.'
}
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
& "$root/eng/Test-ReleasePackages.ps1" -Version $Version -SourceCommit $source -PackageDirectory $feed
$approved = "$record/SHA256SUMS"
$checksums = Get-Content -LiteralPath $approved
if (Compare-Object $checksums (Get-Content -LiteralPath "$feed/SHA256SUMS") -CaseSensitive) { throw 'Wrong build.' }
$work = (New-Item -ItemType Directory -Path $EvidenceDirectory).FullName
$sample = Join-Path $PSScriptRoot 'PostgreSqlPreview4'
$scenario = if ($OperatorDrill) { "$PSScriptRoot/Rc1Operator" } else { $sample }
Copy-Item "$scenario/*.cs", "$root/global.json" -Destination $work
(Get-Content "$sample/Pilot.csproj" -Raw).Replace('0.1.0-preview.4', $Version) | Set-Content "$work/Pilot.csproj"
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
    if ($OperatorDrill) {
        $options = @()
        if ($LocalAlerts) { $options += '--local-alerts' }
        & "$work/bin/Release/net10.0/$exe" @options > operator.log 2>&1
        if ($LASTEXITCODE -or @(Get-Content operator.log | Where-Object { $_ -ceq 'OPERATOR PASS' }).Count -ne 1) {
            throw "Operator drill failed. See $work/operator.log"
        }
        # Run after all application writers have stopped. Use the dedicated roles over
        # the disposable container's local socket and keep the backup inside it.
        docker exec $container pg_dump -U backup_role -d postgres -n drill -Fc -f /tmp/operator.dump
        if ($LASTEXITCODE) { throw 'Backup role could not dump the pilot schema.' }
        docker exec $container pg_restore -U restore_role -d recovery --no-owner --no-privileges --single-transaction /tmp/operator.dump
        if ($LASTEXITCODE) { throw 'Restore role could not restore the pilot schema.' }
        $restored = docker exec $container psql -U restore_role -d recovery -Atc "select outbox_record_id from drill.orcacore_outbox where state='Poisoned' and poison_code='OPERATOR_DRILL'"
        $observed = Get-Content operator.log | Where-Object { $_ -like '{"stage":"poison"*' } | ConvertFrom-Json
        if ($LASTEXITCODE -or !$observed -or @($restored).Count -ne 1 -or $restored -cne $observed.observations.record) {
            throw 'Restored poison record identity mismatch.'
        }
        # Keep the historical pre-ownership package drill runnable.
        $inventory = "select count(*) from pg_tables where schemaname='drill' and tablename in ('orcacore_execution_store','orcacore_instance_authority')"
        $before = docker exec $container psql -U backup_role -d postgres -Atc $inventory
        if ($LASTEXITCODE -or $before -notin @('0','2')) { throw 'Incomplete source authority inventory.' }
        $after = docker exec $container psql -U restore_role -d recovery -Atc $inventory
        if ($LASTEXITCODE -or $after -cne $before) { throw 'Restored authority inventory differs from source.' }
        if ($before -ceq '0') {
            $historical = Get-ChildItem "$root/docs/releases" -Filter '1.0.0-rc.*' -Directory |
                ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -Filter build.json -File -Recurse } |
                Where-Object { (Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json).source -ceq $source }
            if (!$historical) { throw 'Only a recorded pre-ownership build may omit authority tables.' }
        }
        $rotation = $null
        if ($before -ceq '2') {
            $original = docker exec $container psql -U backup_role -d postgres -Atc "select incarnation from drill.orcacore_execution_store"
            if ($LASTEXITCODE -or !$original) { throw 'Missing source identity.' }
            $rotation = Get-Content "$PSScriptRoot/Rc1Operator/RotateRestoredAuthority.sql" -Raw |
                docker exec -i $container psql -XqAt -v ON_ERROR_STOP=1 -U restore_role -d recovery
            if ($LASTEXITCODE -or !$rotation -or [guid]$rotation -eq [guid]$original) { throw 'Restore identity was reused.' }
        }
        [ordered]@{ source=$source; image=$imageId; server=$server; restoredRecord=$restored; newIncarnation=$rotation; passed=$true; logSha256=(Get-FileHash operator.log).Hash } |
            ConvertTo-Json -Compress | Tee-Object -FilePath operator.json
        return
    }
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
