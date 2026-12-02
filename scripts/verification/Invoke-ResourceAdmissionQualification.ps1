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
 $dir='verification/tla/multi-pool-admission'
 if((Get-FileHash "$dir/profiles.json").Hash -ine 'd9832eb80fdef7e61208435abc488ba10f9f332ddff3f48fa09360563bb84d2a' -or
    (Get-FileHash "$dir/MultiPoolAdmission.tla").Hash -ine '655f8f2fe8185b16ab350086f0a56419a33c544a3833765e5a820d85e98d4902'){throw 'Reviewed model/profile identity changed.'}
 $cfgRecords=@(Get-ChildItem "$dir/*.cfg"|Sort-Object Name -CaseSensitive|ForEach-Object { $_.Name+' '+(Get-FileHash $_.FullName).Hash.ToLowerInvariant()+"`n" }) -join ''
 $cfgHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($cfgRecords))).ToLowerInvariant()
 if($cfgHash -cne '9c0f7d2d78add4f2a09096849a4a75c474ba1c7ed18a83557f276eb464192da0'){throw 'Reviewed config closure changed.'}
 $profiles=@(Get-Content "$dir/profiles.json" -Raw|ConvertFrom-Json)
 if($profiles.Count -ne 17){throw 'Exact17 profile inventory required.'}
 $target=Join-Path $output 'models'
 & (Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1') -ModelDirectory "$repo/$dir" -ModuleName MultiPoolAdmission -OutputDirectory $target -TimeoutSeconds 60
 $code=$LASTEXITCODE
 $doc=Get-Content "$target/results.json" -Raw|ConvertFrom-Json
 Assert-EphemeralModelEvidence $profiles $doc $code $revision
 foreach($entry in $profiles){
  $row=@($doc.results|Where-Object profile -CEQ $entry.name)[0]
  if((Get-FileHash "$dir/$($entry.config)").Hash -ine $row.configSha256 -or
     (Get-FileHash "$target/$($entry.name)/$($entry.config)").Hash -ine $row.configSha256){throw 'Config identity changed.'}
  if((Get-FileHash "$target/$($entry.name)/MultiPoolAdmission.tla").Hash -ine (Get-FileHash "$dir/MultiPoolAdmission.tla").Hash){throw 'Executed model identity differs.'}
 }
 $records+=[ordered]@{id='R01';profiles=17;configsSha256=$cfgHash;profilesSha256=(Get-FileHash "$dir/profiles.json").Hash;nativeExit=$code;resultsSha256=(Get-FileHash "$target/results.json").Hash}
}else{
 $inventoryPath='verification/tla/resource-coverage/R01-runtime-inventory.json'
 if((Get-FileHash $inventoryPath).Hash -ine '1fc8b61e53d9db067639755cf6943f734567659ec51c1699fd1faf7bc5f7a3da'){throw 'Reviewed runtime registry changed.'}
 $registry=Get-Content $inventoryPath -Raw|ConvertFrom-Json
 if($registry.schemaVersion -ne 1 -or $registry.case -cne 'R01' -or @($registry.providers).Count -ne 3){throw 'Wrong runtime inventory.'}
 $ids=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 foreach($provider in $registry.providers){if(!$ids.Add([string]$provider.id)){throw 'Duplicate provider.'}}
 if(!$ids.SetEquals([string[]]@('InMemory','PostgreSql','SqlServer'))){throw 'Wrong provider set.'}
 foreach($source in $registry.sourceInputs){if((Get-FileHash $source.path).Hash -ine $source.sha256){throw "Reviewed input changed: $($source.path)"}}
 foreach($provider in $registry.providers){
  if(@($provider.names).Count -ne 8){throw 'Exact eight named rows required per provider.'}
  $directory=Join-Path $output $provider.id;New-Item -ItemType Directory -Path $directory|Out-Null
  $build=@('build',$provider.project,'-c','Release','-warnaserror','--nologo')
  $buildCode=Invoke-EphemeralNative 'dotnet' $build $repo "$directory/build.log"
  if($buildCode -ne 0){throw 'Native build failed.'}
  $arguments=@('test',$provider.project,'-c','Release','--no-build','--no-restore','--filter','FullyQualifiedName~ResourceAdmission_MultiPool','--logger','trx;LogFileName=runtime.trx','--results-directory',$directory)
  $code=Invoke-EphemeralNative 'dotnet' $arguments $repo "$directory/runtime.log"
  $summary=Assert-EphemeralTrx "$directory/runtime.trx" ([string[]]$provider.names) $code
  if($summary.total -ne 8 -or $summary.extraPassed -ne 0){throw 'Missing or extra rows.'}
  $records+=[ordered]@{id=$provider.id;inventorySha256=(Get-FileHash $inventoryPath).Hash;passed=$summary.passed;nativeExit=$code;buildExit=$buildCode;trxSha256=(Get-FileHash "$directory/runtime.trx").Hash}
 }
}
if((Assert-EphemeralRepositoryClean $repo) -cne $revision){throw 'Frozen source changed.'}
[ordered]@{status='passed';sourceRevision=$revision;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;results=$records}|ConvertTo-Json -Depth 10|Set-Content "$output/qualification.json" -Encoding utf8NoBOM
