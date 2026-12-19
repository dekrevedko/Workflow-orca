param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ((Get-Location).Path -cne $repo) { throw 'Run qualification from the repository root.' }
$revision=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$registry=Get-Content (Join-Path $repo 'verification/tla/durable-coverage/probes/D04/runtime-suites.json') -Raw | ConvertFrom-Json
$expectedSuites=@{StepOutcome=30}
if ($registry.schemaVersion -ne 1 -or @($registry.suites).Count -ne 1 -or @($registry.suites.id | Sort-Object -Unique).Count -ne 1) { throw 'Exact D04 runtime registry required.' }
foreach($suite in $registry.suites){if(!$expectedSuites.ContainsKey([string]$suite.id) -or $expectedSuites[$suite.id] -ne $suite.count){throw 'Unknown/changed required backend or case count'}}
$commands=@();$results=@()
foreach ($suite in $registry.suites) {
    $expectation=(& python (Join-Path $repo 'verification/tla/durable-coverage/probes/ownership_inventory.py') $suite.expectation) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Current source inventory validation failed.' }
    if ($expectation.schemaVersion -ne 1 -or @($expectation.names).Count -ne $suite.count -or $expectation.expectedCount -ne $suite.count) { throw 'Wrong exact case inventory.' }
    if(@($expectation.names | Sort-Object -Unique).Count -ne $suite.count){throw 'Unique exact names required'}
    $requiredInputs=@('tests/OrcaCore.Engine.Durable.Tests/Driver/DurableDeadlineWinnerRaceTests.cs','tests/OrcaCore.Engine.Durable.Tests/Driver/DurableStepOutcomeConformanceTests.cs','tests/OrcaCore.Engine.Durable.Tests/Support/DurableTestProvider.cs')
    if(@($expectation.sourceInputs).Count -ne 3 -or @($expectation.sourceInputs.path | Sort-Object -Unique).Count -ne 3 -or @(Compare-Object $requiredInputs @($expectation.sourceInputs.path | Sort-Object)).Count -ne 0){throw 'Exact three reviewed runtime sources required'}
    foreach($input in $expectation.sourceInputs){
        $text=[IO.File]::ReadAllText((Join-Path $repo $input.path)).Replace("`r`n","`n")
        $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
        if($hash -cne $input.sha256){throw "Reviewed contributing source changed: $($input.path)"}
    }
    $directory=Join-Path $output $suite.id
    New-Item -ItemType Directory -Path $directory | Out-Null
    $build=@('build',$suite.project,'-c','Release','-warnaserror','--nologo')
    $code=Invoke-EphemeralNative 'dotnet' $build $repo (Join-Path $directory 'build.log') 1200
    $commands+=[ordered]@{suite=$suite.id;stage='build';arguments=$build;nativeExit=$code}
    if ($code -ne 0) { throw 'Runtime qualification build failed.' }
    $arguments=@('test',$suite.project,'-c','Release','--no-build','--no-restore','--filter',$suite.filter,'--logger','trx;LogFileName=runtime.trx','--results-directory',$directory,'--nologo')
    $code=Invoke-EphemeralNative 'dotnet' $arguments $repo (Join-Path $directory 'runtime.log') 1200
    $commands+=[ordered]@{suite=$suite.id;stage='test';arguments=$arguments;nativeExit=$code}
    $summary=Assert-EphemeralTrx (Join-Path $directory 'runtime.trx') ([string[]]$expectation.names) $code
    if($summary.total -ne $suite.count -or $summary.extraPassed -ne 0){throw 'Exact suite count required; extra passing rows are not accepted'}
    $results+=[ordered]@{id=$suite.id;passed=$summary.passed;expectation=$suite.expectation;successorSha256=$expectation.successorSha256;expectationSha256=(Get-FileHash (Join-Path $repo $suite.expectation)).Hash.ToLowerInvariant();trxSha256=(Get-FileHash (Join-Path $directory 'runtime.trx')).Hash.ToLowerInvariant()}
    Write-Output "$($suite.id) passed its exact$($suite.count) names, with no skipped/empty credit."
}
if ((Assert-EphemeralRepositoryClean $repo) -cne $revision) { throw 'Frozen qualification source changed.' }
[ordered]@{status='passed';sourceRevision=$revision;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();native=$commands;results=$results} | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $output 'qualification.json') -Encoding utf8NoBOM
