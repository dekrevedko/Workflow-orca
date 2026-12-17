param(
    [Parameter(Mandatory)]
    [string] $PackageDirectory,
    [Parameter(Mandatory)]
    [ValidatePattern('\A(?:1\.0\.0|\d+\.\d+\.\d+-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)\z')]
    [string] $Version,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $SourceCommit,
    [ValidateRange(1, 10)]
    [int] $Repetitions = 2,
    [string] $PostgreSqlImage = 'postgres:17-alpine',
    [string] $WindowsPgBin,
    [string] $EvidenceRoot = [IO.Path]::GetTempPath(),
    [ValidateRange(0, 720)]
    [int] $SoakMinutes = 0,
    [switch] $ParallelRestore
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
& (Join-Path $repo 'eng/Test-ReleasePackages.ps1') -Version $Version -SourceCommit $SourceCommit -PackageDirectory $feed
$evidence = Join-Path $EvidenceRoot "orcacore-v1-pilot-$([guid]::NewGuid().ToString('N'))"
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

$files = Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in @('.cs', '.csproj') }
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
    $closure = @('OrcaCore', 'OrcaCore.Core', 'OrcaCore.Dag', 'OrcaCore.Dag.Hosting', 'OrcaCore.Durable.Hosting',
        'OrcaCore.Engine.Durable', 'OrcaCore.Provider.Abstractions', 'OrcaCore.Providers.PostgreSql', 'OrcaCore.Runtime.Protocol')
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
    Invoke-Logged 'fence.log' $app @('--check-fence')
    if ((Get-Content 'fence.log' -Raw).Trim() -cne 'FENCE PASS') { throw 'Fence controls failed.' }
    Write-Receipt 'Fence controls passed for normal return, owner loss and fenced redispatch.'
    $failed = 0
    $oldPassword = $env:POSTGRES_PASSWORD
    $oldContainer = $env:ORCA_V1_CONTAINER
    $oldServer = $env:ORCA_V1_POSTGRES
    $oldBin = $env:ORCA_V1_PG_BIN
    if ($WindowsPgBin) {
        if (!$IsWindows) { throw 'Native mode requires Windows.' }
        $WindowsPgBin = (Resolve-Path -LiteralPath $WindowsPgBin).Path
        foreach ($file in Get-ChildItem "$PSScriptRoot/windows" -File) {
            Write-Receipt "Harness $($file.Name) sha256=$((Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant())"
        }
    }
    $oldRestore = $env:ORCA_V1_RESTORE_JOBS
    $jobs = if ($ParallelRestore) { 4 } else { 1 }
    Write-Receipt "Restore jobs $jobs"
    $oldSoak = $env:ORCA_V1_SOAK_MINUTES
    Write-Receipt "Minimum sustained load minutes $SoakMinutes"
    for ($run = 1; $run -le $Repetitions; $run++) {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $container = $null
        $data = $null
        $log = Join-Path $evidence "run-$run.log"
        try {
            $env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
            if ($WindowsPgBin) {
                $data = Join-Path $evidence "pg-$run"
                $pw = Join-Path $evidence "init-$run.pw"
                $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
                $listener.Start()
                $port = $listener.LocalEndpoint.Port
                $listener.Stop()
                try {
                    [IO.File]::WriteAllText($pw, $env:POSTGRES_PASSWORD)
                    Invoke-Logged "run-$run-init.log" "$WindowsPgBin/initdb.exe" @('-D', $data, '-U', 'postgres',
                        '--auth=scram-sha-256', "--pwfile=$pw", '--locale=C', '--encoding=UTF8')
                } finally { [IO.File]::Delete($pw) }
                # Wait for the launcher only. Descendant server processes can hold a redirected pipe open.
                $start = [Diagnostics.ProcessStartInfo]::new('pwsh')
                foreach ($arg in @('-NoProfile', '-File', "$PSScriptRoot/windows/Start-Database.ps1",
                    '-Bin', $WindowsPgBin, '-Data', $data, '-Port', $port)) { $start.ArgumentList.Add($arg) }
                $launcher = [Diagnostics.Process]::Start($start)
                $launcher.WaitForExit()
                if ($launcher.ExitCode) { throw 'Native PostgreSQL launcher failed.' }
                $env:ORCA_V1_POSTGRES = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
                $env:ORCA_V1_PG_BIN = $WindowsPgBin
                $env:ORCA_V1_CONTAINER = 'windows-local'
                Write-Receipt "Run $run native Windows PostgreSQL with four logical CPUs and 2 GiB job limit. postgres.exe sha256=$((Get-FileHash "$WindowsPgBin/postgres.exe").Hash)"
            } else {
                $created = @(& docker create --pull missing --label 'orcacore.v1-pilot=true' -p '127.0.0.1::5432' --cpus 4 --memory 2g `
                    -e POSTGRES_PASSWORD $PostgreSqlImage 2> (Join-Path $evidence "run-$run-create.log"))
                if ($LASTEXITCODE -ne 0 -or $created.Count -ne 1 -or $created[0] -cnotmatch '^[0-9a-f]{64}$') {
                    throw 'Could not create the dedicated PostgreSQL container.'
                }
                $container = $created[0]
                Invoke-Logged (Join-Path $evidence "run-$run-start.log") 'docker' @('start', $container)
                $image = & docker inspect --format '{{.Image}}' $container
                if ($LASTEXITCODE -ne 0 -or $image -cnotmatch '^sha256:[0-9a-f]{64}$') { throw 'Missing image digest.' }
                $ready = $false
                for ($attempt = 0; $attempt -lt 60; $attempt++) {
                    & docker exec $container pg_isready -h 127.0.0.1 -U postgres *> $null
                    if ($LASTEXITCODE -eq 0) { $ready = $true; break }
                    Start-Sleep -Seconds 1
                }
                if (-not $ready) { throw 'PostgreSQL did not become ready.' }
                $binding = @(& docker port $container 5432/tcp)
                if ($LASTEXITCODE -ne 0 -or $binding.Count -ne 1 -or $binding[0] -notmatch '^127\.0\.0\.1:(\d+)$') {
                    throw 'Expected one loopback port.'
                }
                $env:ORCA_V1_POSTGRES = "Host=127.0.0.1;Port=$($Matches[1]);Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
                $env:ORCA_V1_CONTAINER = $container
                Write-Receipt "Run $run PostgreSQL image $image with four CPUs and 2 GiB memory"
            }
            $env:ORCA_V1_RESTORE_JOBS = $jobs
            $env:ORCA_V1_SOAK_MINUTES = $SoakMinutes
            Invoke-Logged $log $app @()
            $output = Get-Content -LiteralPath $log
            if (@($output | Where-Object { $_ -ceq 'PILOT PASS' }).Count -ne 1 -or $output -cmatch 'PILOT GOVERNANCE RETRY EXHAUSTED') {
                throw 'Expected one successful run and zero governance retry exhaustion reports.'
            }
            Write-Receipt "Run $run passed in $($clock.Elapsed)"
        } catch {
            $failed++
            Write-Receipt "Run $run failed. $($_.Exception.Message)"
        } finally {
            $env:POSTGRES_PASSWORD = $oldPassword
            $env:ORCA_V1_CONTAINER = $oldContainer
            $env:ORCA_V1_POSTGRES = $oldServer
            $env:ORCA_V1_RESTORE_JOBS = $oldRestore
            $env:ORCA_V1_SOAK_MINUTES = $oldSoak
            $env:ORCA_V1_PG_BIN = $oldBin
            if ($data -and (Test-Path "$data/postmaster.pid")) {
                Invoke-Logged "run-$run-stop.log" "$WindowsPgBin/pg_ctl.exe" @('-D', $data, '-m', 'fast', '-w', 'stop')
            }
            if ($container) {
                & docker rm -f -v $container *> (Join-Path $evidence "run-$run-remove.log")
                if ($LASTEXITCODE -ne 0) { throw "Could not remove owned pilot container $container." }
            }
        }
    }
    if ($failed) { throw "$failed of $Repetitions repetitions failed. See $evidence" }
    Write-Receipt "Passed $Repetitions independently initialized repetitions."
} finally { Pop-Location }
