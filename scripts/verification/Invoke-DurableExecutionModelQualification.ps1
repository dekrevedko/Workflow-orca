param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot "EphemeralQualification.psm1") -Force
$OutputDirectory=[IO.Path]::GetFullPath($OutputDirectory)
if(Test-Path -LiteralPath $OutputDirectory){throw "Model evidence directory must be fresh."}
New-Item -ItemType Directory -Path $OutputDirectory | Out-Null
$repo=(Get-Location).Path;$revision=Assert-EphemeralRepositoryClean $repo;$records=@()
foreach($suite in @(@{id='durable-wait-handoff';module='DurableWaitHandoff';count=7},@{id='durable-event-timeout';module='EventTimeout';count=9},@{id='durable-continuation-lease';module='ContinuationLease';count=11},@{id='durable-step-outcome';module='DurableStepOutcome';count=16},@{id='durable-continuation-overlap';module='ContinuationOverlap';count=3},@{id='durable-continuation-origin';module='ContinuationOrigin';count=6},@{id='durable-continuation-reset';module='ContinuationReset';count=3},@{id='durable-stop-handoff';module='DurableStopHandoff';count=5})){
 $dir="verification/tla/$($suite.id)";$output=Join-Path $OutputDirectory $suite.id
 if(Test-Path $output){throw 'Evidence must be fresh'}
 $profiles=@(Get-Content "$dir/profiles.json" -Raw|ConvertFrom-Json)
 if($profiles.Count -ne $suite.count){throw 'Wrong profile count'}
 & ./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory $dir -ModuleName $suite.module -OutputDirectory $output -CheckLivenessAtEnd:($suite.id -cin @('durable-step-outcome','durable-wait-handoff','durable-continuation-lease','durable-stop-handoff'))
 $code=$LASTEXITCODE;$records+=[ordered]@{id=$suite.id;module=$suite.module;profiles=$profiles.Count;nativeExitCode=$code;checkLivenessAtEnd=($suite.id -cin @('durable-step-outcome','durable-wait-handoff','durable-continuation-lease','durable-stop-handoff'))};$records|ConvertTo-Json -Depth 6|Set-Content (Join-Path $OutputDirectory "native.json") -Encoding utf8
 if($code -ne 0){throw 'Native model runner failed'}
 $doc=Get-Content "$output/results.json" -Raw|ConvertFrom-Json
 if(@($doc.results).Count -ne $profiles.Count){throw 'Omitted profile'}
 $expectedNames=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 $actualNames=[Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
 foreach($entry in $profiles){if(!$expectedNames.Add([string]$entry.name)){throw 'Duplicate manifest profile'}}
 foreach($row in $doc.results){if(!$actualNames.Add([string]$row.profile)){throw 'Duplicate result profile'}}
 if(!$actualNames.SetEquals($expectedNames)){throw 'Actual all-profile set differs from manifest'}
 $ordinary=@($profiles|Where-Object kind -CNE 'assumption');$ordinaryDoc=[pscustomobject]@{sourceRevision=$doc.sourceRevision;dirtyDiffSha256=$doc.dirtyDiffSha256;results=@($doc.results|Where-Object kind -CNE 'assumption')}
 Assert-EphemeralModelEvidence $ordinary $ordinaryDoc $code $revision
 foreach($row in $doc.results){
  $entry=@($profiles|Where-Object name -CEQ $row.profile)
  if($entry.Count -ne 1 -or $entry[0].kind -cne $row.kind -or $entry[0].expected -cne $row.expected){throw 'Unknown or changed profile identity'}
  if((Get-FileHash "$dir/$($entry[0].config)").Hash -ine $row.configSha256){throw 'Config mismatch'}
  if($row.kind -ceq 'assumption'){
   $config=Get-Content "$output/$($row.profile)/$($entry[0].config)" -Raw
   $property=@([regex]::Matches($config,'(?m)^PROPERTY\s+(\w+)\s*$'))
   if($property.Count -ne 1 -or $property[0].Groups[1].Value -cne $row.expected -or $config -match '(?m)^PROPERTIES\b'){throw 'Expected sole temporal property'}
   if($row.status -cne 'expected-counterexample' -or $row.exitCode -ne 13 -or !$row.temporalViolation -or @($row.violatedProperties).Count -ne 0){throw 'Wrong temporal classification'}
   $log=Get-Content "$output/$($row.profile)/tlc.log" -Raw
   if($row.stateCounts -notmatch '\b0 states left on queue\b'){throw 'Incomplete temporal control search'}
   if($log -notmatch 'Temporal properties were violated' -or $log -notmatch 'State \d+: Stuttering|Back to state'){throw 'Missing temporal trace'}
  }
 }
 Write-Output "$($suite.id) qualified all$($profiles.Count) exact profiles, including declared temporal controls."
}
if((Assert-EphemeralRepositoryClean $repo) -cne $revision){throw 'Frozen source changed'}
[ordered]@{status='passed';sourceRevision=$revision;suites=$records;temporalAcceptance='Assumption controls require actual temporal violation, no invariant violations, exactly one config PROPERTY equal to expected, and a lasso/stutter trace.'}|ConvertTo-Json -Depth 8|Set-Content (Join-Path $OutputDirectory "qualification.json") -Encoding utf8
