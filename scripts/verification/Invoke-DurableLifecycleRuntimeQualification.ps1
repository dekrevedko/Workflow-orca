param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if ((Get-Location).Path -cne $repo) { throw 'Run qualification from the repository root.' }
$revision=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$registry=(& python (Join-Path $repo 'verification/tla/durable-coverage/probes/ownership_inventory.py') --suites D06) | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw 'Current suite inventory validation failed.' }
$expectedSuites=@{Hosting=17;Durable=47;Bridge=2}
if ($registry.schemaVersion -ne 1 -or @($registry.suites).Count -ne 3 -or @($registry.suites.id | Sort-Object -Unique).Count -ne 3) { throw 'Exact three-suite runtime registry required.' }
foreach($suite in $registry.suites){if(!$expectedSuites.ContainsKey([string]$suite.id) -or $expectedSuites[$suite.id] -ne $suite.count){throw 'Unknown/changed required backend or case count'}}
$expectedInputs=@{
    Hosting=@('tests/OrcaCore.Hosting.Tests/DagEventStoreProbe.cs','tests/OrcaCore.Hosting.Tests/DurableLifecycleOwnershipTests.cs','tests/OrcaCore.Hosting.Tests/WorkflowCatalogReadinessTests.cs','tests/OrcaCore.Hosting.Tests/WorkflowEventDispatcherTests.cs')
    Durable=@('tests/OrcaCore.Engine.Durable.Tests/Driver/DurableStepOutcomeConformanceTests.cs','tests/OrcaCore.Engine.Durable.Tests/Events/DurableCoherentLoadTests.cs','tests/OrcaCore.Engine.Durable.Tests/Events/DurableLifecycleOutboxTests.cs','tests/OrcaCore.Engine.Durable.Tests/Facade/DurableLifecycleFacadeTests.cs','tests/OrcaCore.Engine.Durable.Tests/Facade/DurableOutputObservationTests.cs','tests/OrcaCore.Engine.Durable.Tests/Recovery/DurableRecoveryTests.cs','tests/OrcaCore.Engine.Durable.Tests/Support/DurableTestProvider.cs')
    Bridge=@('tests/OrcaCore.DeveloperSurface.BehaviorContracts/AssemblyInfo.cs','tests/OrcaCore.DeveloperSurface.BehaviorContracts/Phase0BehaviorContract.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/ApplicationJourneyScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/DeadlineRetryScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/DurableFacadeScenarioAdapter.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/DurableScenarioHarness.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/FacadeHostingScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/GlobalUsings.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/LeaseAdmissionScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/LeaseExitScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/LeaseRecoveryScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/Phase0ScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/Section7GovernanceScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/StateProjectionScenarioHost.cs','tests/OrcaCore.DeveloperSurface.BehaviorScenarios/StructuredFanoutScenarioHost.cs','tests/OrcaCore.DeveloperSurface.Guards/ExecutableBehaviorContractGuards.cs','tests/OrcaCore.DeveloperSurface.Guards/FixtureDefinitions.cs','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/application-journey-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/behavior-certification-contracts.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/behavior-exact-call-signatures.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/dag-contract-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/deadline-retry-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/facade-hosting-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/governance-accounting-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/lease-authoring-admission-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/lease-discovery-confirmation-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/lease-retry-exit-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/state-and-codec-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/structured-fanout-scenarios.json','tests/OrcaCore.DeveloperSurface.Guards/Fixtures/v1-public-contract.json')
}
$commands=@();$results=@()
foreach ($suite in $registry.suites) {
    $expectation=(& python (Join-Path $repo 'verification/tla/durable-coverage/probes/ownership_inventory.py') $suite.expectation) | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw 'Current source inventory validation failed.' }
    if ($expectation.schemaVersion -ne 1 -or @($expectation.names).Count -ne $suite.count -or $expectation.expectedCount -ne $suite.count) { throw 'Wrong exact case inventory.' }
    $text=[IO.File]::ReadAllText((Join-Path $repo $expectation.sourceTestPath)).Replace("`r`n","`n").Replace("`r","`n")
    $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
    if ($hash -cne $expectation.sourceTestSha256) { throw 'Reviewed test source changed without exact inventory review.' }
    if(@($expectation.names | Sort-Object -Unique).Count -ne $suite.count){throw 'Unique exact names required'}
    $required=$expectedInputs[$suite.id]
    if(@($expectation.sourceInputs).Count -ne $required.Count -or @($expectation.sourceInputs.path | Sort-Object -Unique).Count -ne $required.Count -or @(Compare-Object @($required) @($expectation.sourceInputs.path)).Count -ne 0){throw 'Exact reviewed contributing source set required'}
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
