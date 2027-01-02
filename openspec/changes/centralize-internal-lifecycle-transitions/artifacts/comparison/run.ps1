# PowerShell 7, .NET SDK 10.0.403, Python 3 and Docker with Linux containers.
# Use a fresh directory. No checkout, installation or cleanup of the user's source tree.
param([Parameter(Mandatory)][string]$Output,
      [ValidateSet('Decisions','Stores')][string]$Mode='Decisions')
$ErrorActionPreference='Stop'
$env:TEMP=$env:TMP=$env:TMPDIR='C:\codex_scratch\tmp'
$env:DOTNET_PROCESSOR_COUNT=4
$env:MSBUILDDISABLENODEREUSE=1
$z=$PSScriptRoot
$repo=(Resolve-Path "$z/../../../../..").Path
if(Test-Path -LiteralPath $Output){throw 'Choose an unused output directory'}
$p=(New-Item -ItemType Directory -Path $Output).FullName
$w=(New-Item -ItemType Directory -Path "$p/stock").FullName
$head='e28dca03'
function Assert-Exit {
    if($LASTEXITCODE){throw "Command failed ($LASTEXITCODE)"}
}
git -C $repo archive --format=zip $head -o "$p/reference.zip" -- src tests samples scripts Directory.Build.props Directory.Packages.props .editorconfig global.json README.md LICENSE
Assert-Exit
tar -xf "$p/reference.zip" -C $w
Assert-Exit

if ($Mode -eq 'Decisions') {
    # Use a primed local NuGet cache for reproducible, offline runs.
    $dir="$p/trials"
    python -B "$z/extract.py" "$w" "$dir"
    Assert-Exit
    foreach($n in 'A','Control','B','C'){
        $project="$dir/$n/Trial.csproj"
        dotnet build $project -c Release -p:Flavor=$n -p:NuGetAudit=false --source "$env:USERPROFILE/.nuget/packages"
        Assert-Exit
        & "$dir/$n/bin/Release/net10.0/Trial.exe" | Tee-Object "$p/check-$n.txt"
        Assert-Exit
    }
    $env:DOTNET_PROCESSOR_COUNT=8
    $env:DOTNET_TieredCompilation=0
    foreach ($run in 'array1','array2'){
        'pass,arm,instances,workers,hz,coldTicks,retainedBytes,count,elapsedTicks,allocatedBytes,p95Ticks,checksum' | Set-Content "$p/$run.csv" -Encoding ascii
        foreach($i in 1..5){
            $arms=@('Control','B','C')
            if ($i%2 -eq 0){[array]::Reverse($arms)}
            foreach($pair in '1-1','10000-1','10000-8'){
                $a,$b=$pair.Split('-')
                foreach($n in $arms){
                    $r=& "$dir/$n/bin/Release/net10.0/Trial.exe" $a $b
                    Assert-Exit
                    "$i,$n,$r" | Add-Content "$p/$run.csv" -Encoding ascii
                }
            }
        }
    }
    python -B "$z/summarize.py" $p
    Assert-Exit
    $env:DOTNET_PROCESSOR_COUNT=4
    Remove-Item Env:DOTNET_TieredCompilation
    python -B "$z/negative.py" "$p"
    Assert-Exit
    foreach($n in 'C','Control','B'){
        foreach ($profile in 'jit','trim','aot'){
            $dest="$p/published/$n-$profile"
            $flags=@()
            if($profile -eq 'aot'){$flags+= '-p:PublishAot=true'}
            if($profile -eq 'trim'){$flags+= '-p:PublishTrimmed=true','-p:TrimMode=full'}
            dotnet publish "$dir/$n/Trial.csproj" -c Release -p:Flavor=$n -p:NuGetAudit=false --source "$env:USERPROFILE/.nuget/packages" -r win-x64 --self-contained true -o $dest @flags
            Assert-Exit
            $bytes=(Get-ChildItem -Path $dest -Recurse -File -Exclude *.pdb|Measure-Object -Property Length -Sum).Sum
            $x=& "$dest/Trial.exe"
            Assert-Exit
            "$n,$profile,$bytes,$LASTEXITCODE,$x" | Tee-Object "$p/$n-$profile.out"
        }
    }
    return
}

$suites=@(
    'Hosting.Tests:FullyQualifiedName~LeaseConfirmationRaceTests.PostgreSqlAutonomousConfirmationRepair|FullyQualifiedName~LeaseConfirmationRaceTests.SqlServerAutonomousConfirmationRepair|FullyQualifiedName~LeaseConfirmationRaceTests.PostgreSqlProcessRestart|FullyQualifiedName~LeaseConfirmationRaceTests.SqlServerProcessRestart',
    'ProviderCertification:FullyQualifiedName~ConfirmationOwnershipTests|FullyQualifiedName~ClaimDispositionTests|FullyQualifiedName~DeadLetterTests.Publication',
    'Providers.PostgreSql.Tests:FullyQualifiedName~ConfirmationOwnershipTests|FullyQualifiedName~DeadLetterTests.Publication',
    'Providers.SqlServer.Tests:FullyQualifiedName~ConfirmationOwnershipTests|FullyQualifiedName~DeadLetterTests.Publication',
    'Core.Tests:FullyQualifiedName~LifecycleMachineTests|FullyQualifiedName~ExecutionStatusDeriverTests|FullyQualifiedName~InstanceDecisionOrder',
    'Engine.Ephemeral.Tests:FullyQualifiedName~Lifecycle|FullyQualifiedName~Cancellation',
    'Engine.Durable.Tests:FullyQualifiedName~Lifecycle|FullyQualifiedName~Cancellation|FullyQualifiedName~LeaseConfirmationTransitionTests|FullyQualifiedName~ProtectedStepLeaseRecovery'
)
foreach($arm in 'control','candidate'){
    $tree=$w
    if($arm -eq 'candidate'){
        $tree=(New-Item -ItemType Directory -Path "$p/lab").FullName
        tar -xf "$p/reference.zip" -C $tree
        Assert-Exit
        python -B "$z/wire.py" $tree
        Assert-Exit
    }
    $results=(New-Item -ItemType Directory "$p/$arm-results").FullName
    foreach($item in $suites){
        $part,$filter=$item.Split(':',2)
        $extra=@()
        if($part -eq 'Hosting.Tests'){$extra=@('--','xUnit.Explicit=on')}
        dotnet test "$tree/tests/OrcaCore.$part" -c Release --filter $filter --logger "trx;LogFileName=$part.trx" --results-directory $results @extra
        Assert-Exit
    }
    Push-Location $tree
    try {
        git apply --whitespace=nowarn "$z/outbox.patch"
        Assert-Exit
        $env:TRANSITION_TEST_OUTPUT=$results
        foreach($part in 'ProviderCertification','Providers.PostgreSql.Tests','Providers.SqlServer.Tests'){
            dotnet test "tests/OrcaCore.$part" -c Release --filter 'FullyQualifiedName~DeadLetterTests.Publication'
            Assert-Exit
        }
    } finally {
        Remove-Item Env:TRANSITION_TEST_OUTPUT -ErrorAction SilentlyContinue
        Pop-Location
    }
}
