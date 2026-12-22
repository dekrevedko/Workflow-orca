param([Parameter(Mandatory)][ValidateSet('Models','Runtime')][string]$Lane,
      [Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if((Get-Location).Path -cne $repo){throw 'Run from repository root.'}
$revision=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$records=@()
if($Lane -ceq 'Models'){
 $dir='verification/tla/resource-pool-resize'
 if((Get-FileHash "$dir/profiles.json").Hash -ine '3f0f36c8c2a7fc814c6a27050cd9f1c5aa6a612844de3165d27d41d3acf20b44' -or
    (Get-FileHash "$dir/ResourcePoolResize.tla").Hash -ine '58ab1d01901756464b04e334442b5eb53c280603ef0849d8e14e54d7996ffe3e'){throw 'Reviewed model/profile identity changed.'}
 $cfgRecords=@(Get-ChildItem "$dir/*.cfg"|Sort-Object Name -CaseSensitive|ForEach-Object { $_.Name+' '+(Get-FileHash $_.FullName).Hash.ToLowerInvariant()+"`n" }) -join ''
 $cfgHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($cfgRecords))).ToLowerInvariant()
 if($cfgHash -cne 'dfde67ca5bc3fb1f725d15e1c1bed6dabb3e93af50e8198f7f4fe33bfe7ac115'){throw 'Reviewed config closure changed.'}
 $profiles=@(Get-Content "$dir/profiles.json" -Raw|ConvertFrom-Json)
 if($profiles.Count -ne 21){throw 'Exact21 profile inventory required.'}
 $target=Join-Path $output 'models'
 & (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -ModelDirectory "$repo/$dir" -ModuleName ResourcePoolResize -OutputDirectory $target -TimeoutSeconds 90 -CheckLivenessAtEnd
 $code=$LASTEXITCODE
 if($code -ne 0){throw 'Native model runner failed.'}
 $doc=Get-Content "$target/results.json" -Raw|ConvertFrom-Json
 $ordinary=@($profiles|Where-Object kind -CNE 'assumption')
 $ordinaryDoc=[pscustomobject]@{sourceRevision=$doc.sourceRevision;dirtyDiffSha256=$doc.dirtyDiffSha256;results=@($doc.results|Where-Object kind -CNE 'assumption')}
 Assert-EphemeralModelEvidence $ordinary $ordinaryDoc $code $revision
 if(@($doc.results).Count -ne 21 -or @($profiles|Where-Object kind -CEQ 'assumption').Count -ne 1){throw 'Exact complete profile set required.'}
 $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 foreach($entry in $profiles){
  $rows=@($doc.results|Where-Object profile -CEQ $entry.name)
  if($rows.Count -ne 1 -or !$seen.Add([string]$entry.name)){throw 'Missing/duplicate profile.'};$row=$rows[0]
  if($entry.kind -cne $row.kind -or $entry.expected -cne $row.expected){throw 'Profile classification changed.'}
  if((Get-FileHash "$dir/$($entry.config)").Hash -ine $row.configSha256 -or
     (Get-FileHash "$target/$($entry.name)/$($entry.config)").Hash -ine $row.configSha256){throw 'Config identity changed.'}
  if((Get-FileHash "$target/$($entry.name)/ResourcePoolResize.tla").Hash -ine (Get-FileHash "$dir/ResourcePoolResize.tla").Hash){throw 'Executed model differs.'}
  if($entry.kind -ceq 'assumption'){
   $config=Get-Content "$target/$($entry.name)/$($entry.config)" -Raw
   $config=[regex]::Replace($config,'(?s)\(\*.*?\*\)','');$config=[regex]::Replace($config,'(?m)\\\*.*$','')
   $blocks=[regex]::Matches($config,'(?ms)^[ \t]*PROPERT(?:Y|IES)[ \t]+(?<body>.*?)(?=^[ \t]*(?:SPECIFICATION|INIT|NEXT|CONSTANTS?|INVARIANTS?|PROPERT(?:Y|IES)|CONSTRAINTS?|ACTION_CONSTRAINTS?|SYMMETRY|VIEW|ALIAS|CHECK_DEADLOCK|POSTCONDITION)[ \t]|\z)')
   if($blocks.Count -ne 1 -or $blocks[0].Groups['body'].Value.Trim() -cne $entry.expected){throw 'Temporal control must configure the sole expected property.'}
   $log=Get-Content "$target/$($entry.name)/tlc.log" -Raw
   if($row.status -cne 'expected-counterexample' -or $row.exitCode -ne 13 -or $row.temporalViolation -isnot [bool] -or !$row.temporalViolation -or @($row.violatedProperties).Count -ne 0 -or
      $row.stateCounts -notmatch '\b0 states left on queue\b' -or $log -notmatch 'Temporal properties were violated\.' -or $log -notmatch 'State \d+: Stuttering|Back to state'){throw 'Wrong temporal native/trace/queue classification.'}
  }
 }
 $records+=[ordered]@{id='R02';profiles=21;configsSha256=$cfgHash;profilesSha256=(Get-FileHash "$dir/profiles.json").Hash;nativeExit=$code;resultsSha256=(Get-FileHash "$target/results.json").Hash}
}else{
 $inventoryPath='verification/tla/resource-coverage/R02-runtime-inventory.json'
 if((Get-FileHash $inventoryPath).Hash -ine 'ae4f0c47ad07c6c1cb1ed9c54f8455e1613b9ebc84070941660406032b144483'){throw 'Reviewed runtime registry changed.'}
 $registry=Get-Content $inventoryPath -Raw|ConvertFrom-Json
 if($registry.schemaVersion -ne 1 -or $registry.case -cne 'R02' -or @($registry.providers).Count -ne 3){throw 'Wrong runtime inventory.'}
 $ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 foreach($provider in $registry.providers){if(!$ids.Add([string]$provider.id)){throw 'Duplicate provider.'}}
 if(!$ids.SetEquals([string[]]@('InMemory','PostgreSql','SqlServer'))){throw 'Wrong provider set.'}
 foreach($source in $registry.sourceInputs){if((Get-FileHash $source.path).Hash -ine $source.sha256){throw "Reviewed input changed: $($source.path)"}}
 foreach($provider in $registry.providers){
  if(@($provider.names).Count -ne 16){throw 'Exact sixteen named rows required per provider.'}
  $directory=Join-Path $output $provider.id;New-Item -ItemType Directory -Path $directory|Out-Null
  $build=@('build',$provider.project,'-c','Release','-warnaserror','--nologo')
  $buildCode=Invoke-EphemeralNative 'dotnet' $build $repo "$directory/build.log"
  if($buildCode -ne 0){throw 'Native build failed.'}
  $arguments=@('test',$provider.project,'-c','Release','--no-build','--no-restore','--filter',$provider.filter,'--logger','trx;LogFileName=runtime.trx','--results-directory',$directory)
  $code=Invoke-EphemeralNative 'dotnet' $arguments $repo "$directory/runtime.log"
  $summary=Assert-EphemeralTrx "$directory/runtime.trx" ([string[]]$provider.names) $code
  if($summary.total -ne 16 -or $summary.extraPassed -ne 0){throw 'Missing or extra rows.'}
  $records+=[ordered]@{id=$provider.id;inventorySha256=(Get-FileHash $inventoryPath).Hash;passed=$summary.passed;nativeExit=$code;buildExit=$buildCode;trxSha256=(Get-FileHash "$directory/runtime.trx").Hash}
 }
}
if((Assert-EphemeralRepositoryClean $repo) -cne $revision){throw 'Frozen source changed.'}
[ordered]@{status='passed';sourceRevision=$revision;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;results=$records}|ConvertTo-Json -Depth 10|Set-Content "$output/qualification.json" -Encoding utf8NoBOM
