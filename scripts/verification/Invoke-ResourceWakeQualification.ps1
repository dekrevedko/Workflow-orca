param([Parameter(Mandatory)][ValidateSet('Models','Runtime')][string]$Lane,
      [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if((Get-Location).Path -cne $repo){throw 'Run from repository root.'}
$revision=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$runtimePath='verification/tla/resource-coverage/R04-runtime-inventory.json'
$modelPath='verification/tla/resource-coverage/R04-model-inventory.json'
if((Get-FileHash $runtimePath).Hash -ine '3f873b4113079f90892f4e479c1bf84f0ef311210a2bbeb63cfbbfb925374f84' -or
   (Get-FileHash $modelPath).Hash -ine 'd827195148e30b91b314c4d798e25316c18479c3a3e75aede2fc5dd02810a635' -or
   (Get-FileHash 'scripts/verification/test_resource_wake_controls.py').Hash -ine 'c3cd205230be5706ba47a893c21f810e8cc56ad98c19c4fec8a8f74294f5c609'){
    throw '[R04.ReviewedInputs] Reviewed runtime/model/control identity changed.'
}
$runtime=Get-Content $runtimePath -Raw|ConvertFrom-Json
if($runtime.schemaVersion -ne 1 -or $runtime.case -cne 'R04' -or @($runtime.providers).Count -ne 3 -or @($runtime.hosted.names).Count -ne 16){throw 'Wrong R04 inventory.'}
$ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach($provider in $runtime.providers){if(!$ids.Add([string]$provider.id) -or @($provider.names).Count -ne 4){throw 'Wrong/duplicate provider inventory.'}}
if(!$ids.SetEquals([string[]]@('InMemory','PostgreSql','SqlServer'))){throw 'Wrong provider set.'}
foreach($source in @($runtime.sourceInputs)+@($runtime.bookkeepingInputs)){if((Get-FileHash $source.path).Hash -ine $source.sha256){throw "Reviewed source changed: $($source.path)"}}
$records=@()
if($Lane -ceq 'Runtime'){
    foreach($provider in @($runtime.providers)+@($runtime.hosted)){
        $directory=Join-Path $output $provider.id;New-Item -ItemType Directory -Path $directory|Out-Null
        $build=Invoke-EphemeralNative 'dotnet' @('build',$provider.project,'-c','Release','-warnaserror','--nologo') $repo "$directory/build.log"
        if($build -ne 0){throw 'Native build failed.'}
        $compile=Invoke-EphemeralNative 'dotnet' @('msbuild',$provider.project,'-getItem:Compile','-p:Configuration=Release') $repo "$directory/compile.json"
        if($compile -ne 0){throw 'Compile discovery failed.'}
        $compiled=Get-Content "$directory/compile.json" -Raw|ConvertFrom-Json
        $paths=@($compiled.Items.Compile|ForEach-Object {[IO.Path]::GetRelativePath($repo,$_.FullPath).Replace('\','/')})
        foreach($required in $provider.compiledSources){if($required -cnotin $paths){throw "Source excluded from actual compilation: $required"}}
        foreach($excluded in $provider.excludedSources){if($excluded -cin $paths){throw "Archived source unexpectedly compiled: $excluded"}}
        $arguments=@('test',$provider.project,'-c','Release','--no-build','--no-restore','--filter',$provider.filter,
            '--logger','trx;LogFileName=runtime.trx','--results-directory',$directory)
        if($provider.explicit){$arguments+=@('--','xUnit.Explicit=on')}
        $code=Invoke-EphemeralNative 'dotnet' $arguments $repo "$directory/runtime.log"
        $summary=Assert-EphemeralTrx "$directory/runtime.trx" ([string[]]$provider.names) $code
        if($summary.total -ne @($provider.names).Count -or $summary.extraPassed -ne 0){throw 'Missing/extra runtime rows.'}
        $records+=[ordered]@{id=$provider.id;passed=$summary.passed;nativeExit=$code;buildExit=$build;compileExit=$compile;
            compileSha256=(Get-FileHash "$directory/compile.json").Hash;trxSha256=$summary.trxSha256}
    }
    $compile=Invoke-EphemeralNative 'dotnet' @('msbuild',$runtime.exclusionProject,'-getItem:Compile','-p:Configuration=Release') $repo "$output/excluded-project-compile.json"
    if($compile -ne 0){throw 'Archived-source compile discovery failed.'}
    $compiled=Get-Content "$output/excluded-project-compile.json" -Raw|ConvertFrom-Json
    $paths=@($compiled.Items.Compile|ForEach-Object {[IO.Path]::GetRelativePath($repo,$_.FullPath).Replace('\','/')})
    foreach($excluded in $runtime.excludedSources){if($excluded -cin $paths){throw "Archived durable test unexpectedly compiled: $excluded"}}
    $records+=[ordered]@{id='ExcludedDurableSources';compileExit=$compile;excluded=3;compileSha256=(Get-FileHash "$output/excluded-project-compile.json").Hash}
}else{
    . (Join-Path $PSScriptRoot 'Test-HistoricalWaitQualification.ps1')
    $null=Get-HistoricalCheckerBody (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -AuthenticateCaptureRegion
    $model=Get-Content $modelPath -Raw|ConvertFrom-Json
    if($model.case -cne 'R04' -or $model.module -cne 'GrantWake' -or $model.count -ne 10){throw 'Wrong exact model set.'}
    $dir=[string]$model.directory
    if((Get-FileHash "$dir/GrantWake.tla").Hash -ine $model.sourceSha256 -or (Get-FileHash "$dir/profiles.json").Hash -ine $model.profilesSha256){throw '[R04.Models] Model/profile changed.'}
    $cfgRecords=@(Get-ChildItem "$dir/*.cfg"|Sort-Object Name -CaseSensitive|ForEach-Object { $_.Name+' '+(Get-FileHash $_.FullName).Hash.ToLowerInvariant()+"`n" }) -join ''
    $cfgHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($cfgRecords))).ToLowerInvariant()
    if($cfgHash -cne $model.configClosureSha256){throw '[R04.ConfigClosure] Reviewed config bytes changed.'}
    $profiles=@(Get-Content "$dir/profiles.json" -Raw|ConvertFrom-Json)
    if($profiles.Count -ne 10 -or @($profiles|Where-Object kind -CEQ 'assumption').Count -ne 1){throw 'Wrong profile count.'}
    $progress=Get-Content "$dir/Progress.cfg" -Raw
    if($progress -cnotmatch '(?m)^PROPERTIES EventualSettlement ResumeEventuallyConsumed\s*$'){throw 'Both normal progress properties required.'}
    $target=Join-Path $output 'models'
    & (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -ModelDirectory "$repo/$dir" -ModuleName GrantWake -OutputDirectory $target -TimeoutSeconds 90 -CheckLivenessAtEnd
    $code=$LASTEXITCODE;if($code -ne 0){throw 'Native model runner failed.'}
    $doc=Get-Content "$target/results.json" -Raw|ConvertFrom-Json
    if($doc.jarSha256 -ine '936a262061c914694dfd669a543be24573c45d5aa0ff20a8b96b23d01e050e88' -or $doc.tlcRelease -cne 'v1.7.4'){throw 'Wrong pinned TLC.'}
    $ordinary=@($profiles|Where-Object kind -CNE 'assumption')
    $ordinaryDoc=[pscustomobject]@{sourceRevision=$doc.sourceRevision;dirtyDiffSha256=$doc.dirtyDiffSha256;results=@($doc.results|Where-Object kind -CNE 'assumption')}
    Assert-EphemeralModelEvidence $ordinary $ordinaryDoc $code $revision
    if(@($doc.results).Count -ne 10){throw 'Incomplete profile set.'}
    foreach($entry in $profiles){
        $rows=@($doc.results|Where-Object profile -CEQ $entry.name)
        if($rows.Count -ne 1){throw 'Missing/duplicate model row.'};$row=$rows[0]
        if($row.kind -cne $entry.kind -or $row.expected -cne $entry.expected){throw 'Changed profile metadata.'}
        if((Get-FileHash "$target/$($entry.name)/GrantWake.tla").Hash -ine $model.sourceSha256 -or
           (Get-FileHash "$dir/$($entry.config)").Hash -ine $row.configSha256 -or
           (Get-FileHash "$target/$($entry.name)/$($entry.config)").Hash -ine $row.configSha256){throw 'Executed model/config differs.'}
        if($entry.kind -ceq 'assumption'){
            if($entry.name -cne 'UnscheduledWork' -or $entry.expected -cne 'ResumeEventuallyConsumed'){throw 'Unreviewed temporal profile.'}
            $config=Get-Content "$target/$($entry.name)/$($entry.config)" -Raw
            $config=[regex]::Replace($config,'(?s)\(\*.*?\*\)','');$config=[regex]::Replace($config,'(?m)\\\*.*$','')
            $blocks=[regex]::Matches($config,'(?ms)^[ \t]*PROPERT(?:Y|IES)[ \t]+(?<body>.*?)(?=^[ \t]*(?:SPECIFICATION|INIT|NEXT|CONSTANTS?|INVARIANTS?|PROPERT(?:Y|IES)|CONSTRAINTS?|ACTION_CONSTRAINTS?|SYMMETRY|VIEW|ALIAS|CHECK_DEADLOCK|POSTCONDITION)[ \t]|\z)')
            $log=Get-Content "$target/$($entry.name)/tlc.log" -Raw
            if($blocks.Count -ne 1 -or $blocks[0].Groups['body'].Value.Trim() -cne 'ResumeEventuallyConsumed' -or
               $row.status -cne 'expected-counterexample' -or $row.exitCode -ne 13 -or $row.temporalViolation -isnot [bool] -or !$row.temporalViolation -or
               @($row.violatedProperties).Count -ne 0 -or $row.stateCounts -notmatch '\b0 states left on queue\b' -or
               $log -notmatch 'Temporal properties were violated\.' -or $log -notmatch 'State \d+: Stuttering|Back to state'){throw 'Wrong temporal native/trace/queue result.'}
        }
    }
    $captured=Get-Content "$target/source-manifest.json" -Raw|ConvertFrom-Json
    foreach($required in @($runtime.sourceInputs.path)+@('scripts/verification/Invoke-ResourceWakeQualification.ps1','scripts/verification/test_resource_wake_controls.py','.github/workflows/resource-governance.yml')){
        if(@($captured|Where-Object path -CEQ $required).Count -ne 1){throw "Declared source omitted from actual capture: $required"}
    }
    $records+=[ordered]@{id='GrantWake';profiles=10;nativeExit=$code;configClosureSha256=$cfgHash;resultsSha256=(Get-FileHash "$target/results.json").Hash}
}
if((Assert-EphemeralRepositoryClean $repo) -cne $revision){throw 'Frozen source changed.'}
[ordered]@{status='passed';sourceRevision=$revision;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;results=$records}|ConvertTo-Json -Depth 10|Set-Content "$output/qualification.json" -Encoding utf8NoBOM
