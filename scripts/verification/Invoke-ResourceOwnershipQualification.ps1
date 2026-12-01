param([Parameter(Mandatory)][ValidateSet('Models','Runtime','Processes','Compatibility')][string]$Lane,
      [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if((Get-Location).Path -cne $repo){throw 'Run from repository root.'}
$revision=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$records=@()
$runtimePath='verification/tla/resource-coverage/R03-runtime-inventory.json'
$modelPath='verification/tla/resource-coverage/R03-model-inventory.json'
if((Get-FileHash $runtimePath).Hash -ine '3e21db93cc149d932bc226cada43cb3cbfaf96f41bcbf27710d89e2e90334359' -or
   (Get-FileHash $modelPath).Hash -ine 'a56045a56c00ef2b3f96e53564db2ff1aef0cab253f0ce335dba6535b81d3fca' -or
   (Get-FileHash 'scripts/verification/test_resource_ownership_controls.py').Hash -ine 'd60c7e429ce73f097758ae799c20f8f5171c024c031c199ee4c79c0b89f2f204'){
    throw '[R03.ReviewedInputs] Reviewed runtime/model/control identity changed.'
}
$runtime=Get-Content $runtimePath -Raw|ConvertFrom-Json
if($runtime.schemaVersion -ne 1 -or $runtime.case -cne 'R03' -or @($runtime.providers).Count -ne 3 -or
   @($runtime.unitNames).Count -ne 6 -or @($runtime.compatibilityNames).Count -ne 1){throw 'Wrong R03 inventory.'}
$ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach($provider in $runtime.providers){if(!$ids.Add([string]$provider.id) -or @($provider.names).Count -ne 39){throw 'Wrong/duplicate provider inventory.'}}
if(!$ids.SetEquals([string[]]@('InMemory','PostgreSql','SqlServer'))){throw 'Wrong provider set.'}
foreach($source in $runtime.sourceInputs){if((Get-FileHash $source.path).Hash -ine $source.sha256){throw "Reviewed source changed: $($source.path)"}}

function Invoke-R03Tests($provider,[string[]]$names,[string]$filter,[string]$directory,[switch]$Explicit){
    New-Item -ItemType Directory -Path $directory|Out-Null
    $build=Invoke-EphemeralNative 'dotnet' @('build',$provider.project,'-c','Release','-warnaserror','--nologo') $repo "$directory/build.log"
    if($build -ne 0){throw 'Native build failed.'}
    $arguments=@('test',$provider.project,'-c','Release','--no-build','--no-restore','--filter',$filter,
        '--logger','trx;LogFileName=runtime.trx','--results-directory',$directory)
    if($Explicit){$arguments+=@('--','xUnit.Explicit=on')}
    $code=Invoke-EphemeralNative 'dotnet' $arguments $repo "$directory/runtime.log"
    $summary=Assert-EphemeralTrx "$directory/runtime.trx" $names $code
    if($summary.total -ne $names.Count -or $summary.extraPassed -ne 0){throw 'Missing/extra runtime rows.'}
    return [ordered]@{id=$provider.id;nativeExit=$code;buildExit=$build;passed=$summary.passed;trxSha256=$summary.trxSha256}
}

if($Lane -ceq 'Models'){
    . (Join-Path $PSScriptRoot 'Test-HistoricalWaitQualification.ps1')
    $null=Get-HistoricalCheckerBody (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -AuthenticateCaptureRegion
    $models=(Get-Content $modelPath -Raw|ConvertFrom-Json).models
    if(@($models).Count -ne 2 -or @($models|Where-Object module -CEQ 'GrantOwnershipProof').Count -ne 1 -or
       @($models|Where-Object module -CEQ 'ResourceGrant').Count -ne 1){throw 'Wrong exact model set.'}
    foreach($model in $models){
        $dir=[string]$model.directory;$module=[string]$model.module
        if((Get-FileHash "$dir/$module.tla").Hash -ine $model.sourceSha256 -or
           (Get-FileHash "$dir/profiles.json").Hash -ine $model.profilesSha256){throw '[R03.Models] Model/manifest changed.'}
        $cfgRecords=@(Get-ChildItem "$dir/*.cfg"|Sort-Object Name -CaseSensitive|ForEach-Object { $_.Name+' '+(Get-FileHash $_.FullName).Hash.ToLowerInvariant()+"`n" }) -join ''
        $cfgHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($cfgRecords))).ToLowerInvariant()
        if($cfgHash -cne $model.configClosureSha256){throw '[R03.ConfigClosure] Reviewed config bytes changed.'}
        $profiles=@(Get-Content "$dir/profiles.json" -Raw|ConvertFrom-Json)
        if($profiles.Count -ne $model.count -or $model.count -ne $(if($module -ceq 'GrantOwnershipProof'){20}else{13})){throw 'Wrong exact profile count.'}
        $target=Join-Path $output $module
        & (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -ModelDirectory "$repo/$dir" -ModuleName $module -OutputDirectory $target -TimeoutSeconds 90 -CheckLivenessAtEnd
        $code=$LASTEXITCODE
        if($code -ne 0){throw 'Native model runner failed.'}
        $doc=Get-Content "$target/results.json" -Raw|ConvertFrom-Json
        if($doc.jarSha256 -ine '936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88' -or $doc.tlcRelease -cne 'v1.7.4'){throw 'Wrong pinned TLC.'}
        $ordinary=@($profiles|Where-Object kind -CNE 'assumption')
        $ordinaryDoc=[pscustomobject]@{sourceRevision=$doc.sourceRevision;dirtyDiffSha256=$doc.dirtyDiffSha256;results=@($doc.results|Where-Object kind -CNE 'assumption')}
        Assert-EphemeralModelEvidence $ordinary $ordinaryDoc $code $revision
        if(@($doc.results).Count -ne $profiles.Count){throw 'Incomplete profile set.'}
        foreach($entry in $profiles){
            $rows=@($doc.results|Where-Object profile -CEQ $entry.name)
            if($rows.Count -ne 1){throw 'Missing/duplicate model row.'};$row=$rows[0]
            if($row.kind -cne $entry.kind -or $row.expected -cne $entry.expected){throw 'Changed model metadata.'}
            if((Get-FileHash "$target/$($entry.name)/$module.tla").Hash -ine $model.sourceSha256 -or
               (Get-FileHash "$dir/$($entry.config)").Hash -ine $row.configSha256 -or
               (Get-FileHash "$target/$($entry.name)/$($entry.config)").Hash -ine $row.configSha256){throw 'Executed model/config bytes differ.'}
            if($entry.kind -ceq 'assumption'){
                if($module -cne 'ResourceGrant' -or $entry.name -cne 'DisabledRecovery' -or $entry.expected -cne 'ClosureProgress'){throw 'Unreviewed temporal profile.'}
                $config=Get-Content "$target/$($entry.name)/$($entry.config)" -Raw
                $config=[regex]::Replace($config,'(?s)\(\*.*?\*\)','');$config=[regex]::Replace($config,'(?m)\\\*.*$','')
                $blocks=[regex]::Matches($config,'(?ms)^[ \t]*PROPERT(?:Y|IES)[ \t]+(?<body>.*?)(?=^[ \t]*(?:SPECIFICATION|INIT|NEXT|CONSTANTS?|INVARIANTS?|PROPERT(?:Y|IES)|CONSTRAINTS?|ACTION_CONSTRAINTS?|SYMMETRY|VIEW|ALIAS|CHECK_DEADLOCK|POSTCONDITION)[ \t]|\z)')
                $log=Get-Content "$target/$($entry.name)/tlc.log" -Raw
                if($blocks.Count -ne 1 -or $blocks[0].Groups['body'].Value.Trim() -cne 'ClosureProgress' -or
                   $row.status -cne 'expected-counterexample' -or $row.exitCode -ne 13 -or $row.temporalViolation -isnot [bool] -or !$row.temporalViolation -or
                   @($row.violatedProperties).Count -ne 0 -or $row.stateCounts -notmatch '\b0 states left on queue\b' -or
                   $log -notmatch 'Temporal properties were violated\.' -or $log -notmatch 'State \d+: Stuttering|Back to state'){throw 'Wrong temporal native/trace/queue result.'}
            }
        }
        $records+=[ordered]@{id=$module;profiles=$profiles.Count;configClosureSha256=$cfgHash;nativeExit=$code;resultsSha256=(Get-FileHash "$target/results.json").Hash}
    }
}elseif($Lane -ceq 'Runtime'){
    foreach($provider in $runtime.providers){
        $records+=Invoke-R03Tests $provider ([string[]]@($provider.names+$provider.flankNames)) $provider.filter (Join-Path $output $provider.id)
    }
    $unitProvider=[pscustomobject]@{id='FactAndNullGate';project='tests/OrcaCore.ProviderCertification'}
    $records+=Invoke-R03Tests $unitProvider ([string[]]$runtime.unitNames) 'FullyQualifiedName~ResourceOwnershipConfirmationTests' (Join-Path $output 'facts')
}elseif($Lane -ceq 'Processes'){
    $oldOutput=$env:ORCA_R03_PROCESS_OUTPUT
    try{
        foreach($provider in @($runtime.providers|Where-Object id -CNE 'InMemory')){
            if(@($provider.processNames).Count -ne 4){throw 'Four exact OS cuts required per relational backend.'}
            $env:ORCA_R03_PROCESS_OUTPUT=Join-Path $output ($provider.id+'-evidence')
            $records+=Invoke-R03Tests $provider ([string[]]$provider.processNames) $provider.processFilter (Join-Path $output $provider.id)
            $proofs=@(Get-ChildItem $env:ORCA_R03_PROCESS_OUTPUT -Recurse -Filter verified.json)
            if($proofs.Count -ne 4){throw 'Missing/extra process evidence.'}
            $cuts=[Collections.Generic.HashSet[int]]::new()
            foreach($file in $proofs){
                $proof=Get-Content $file.FullName -Raw|ConvertFrom-Json
                if(!$cuts.Add([int]$proof.cut) -or $proof.firstKilled -isnot [bool] -or !$proof.firstKilled -or
                   $proof.firstExitCode -eq 0 -or $proof.ExitCode -ne 0 -or $proof.firstPid -eq $proof.recoveredPid -or
                   $proof.physical.Entries -ne 1 -or $proof.physical.Returns -ne 1 -or $proof.afterDeath.Entries -ne 0 -or
                   $proof.afterDeath.Returns -ne 0 -or $proof.confirmationCommits -ne 1){throw 'Invalid OS-death/physical evidence.'}
            }
            if(!$cuts.SetEquals([int[]]@(0,1,2,3))){throw 'Wrong process cut set.'}
        }
    }finally{$env:ORCA_R03_PROCESS_OUTPUT=$oldOutput}
}else{
    $oldSource=Join-Path $repo ('.codex-run/resource-old-source-'+[Guid]::NewGuid().ToString('N'))
    $code=Invoke-EphemeralNative 'git' @('worktree','add','--detach',$oldSource,[string]$runtime.oldBinarySource) $repo "$output/old-worktree.log"
    if($code -ne 0){throw 'Cannot create clean historical build.'}
    if((& git -C $oldSource rev-parse HEAD).Trim() -cne $runtime.oldBinarySource -or
       (& git -C $oldSource status --porcelain=v1 -z)){throw 'Historical build source is not exact and clean.'}
    $code=Invoke-EphemeralNative 'dotnet' @('build',"$oldSource/src/OrcaCore.Durable.Hosting/OrcaCore.Durable.Hosting.csproj",'-c','Release','-warnaserror','--nologo') $repo "$output/old-build.log"
    if($code -ne 0){throw 'Historical build failed.'}
    $oldPath="$oldSource/src/OrcaCore.Durable.Hosting/bin/Release/net10.0/OrcaCore.Durable.Hosting.dll"
    $oldPathEnvironment=$env:ORCA_R03_OLD_HOSTING_PATH
    try{
        $env:ORCA_R03_OLD_HOSTING_PATH=$oldPath
        $compatProvider=[pscustomobject]@{id='ActualOldBinary';project='tests/OrcaCore.ProviderCertification'}
        $records+=Invoke-R03Tests $compatProvider ([string[]]$runtime.compatibilityNames) 'FullyQualifiedName~ResourceOwnershipOldBinaryTests' (Join-Path $output 'compatibility') -Explicit
    }finally{$env:ORCA_R03_OLD_HOSTING_PATH=$oldPathEnvironment}
    if((& git -C $oldSource status --porcelain=v1 -z)){throw 'Historical build source drifted.'}
    $records+=[ordered]@{id='HistoricalBuild';revision=$runtime.oldBinarySource;tree=(& git -C $oldSource rev-parse 'HEAD^{tree}').Trim();
        hostingSha256=(Get-FileHash $oldPath).Hash;engineSha256=(Get-FileHash "$oldSource/src/OrcaCore.Durable.Hosting/bin/Release/net10.0/OrcaCore.Engine.Durable.dll").Hash}
}
if((Assert-EphemeralRepositoryClean $repo) -cne $revision){throw 'Frozen source changed.'}
[ordered]@{status='passed';sourceRevision=$revision;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;results=$records}|
    ConvertTo-Json -Depth 12|Set-Content "$output/qualification.json" -Encoding utf8NoBOM
