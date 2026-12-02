[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if (!$OutputDirectory) { $OutputDirectory = '.codex-run/ephemeral-validator/' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff') }
$output = New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$checks = [Collections.Generic.List[object]]::new()
function Check([string]$Name, [scriptblock]$Action, [string]$Reject = '') {
    $status = 'failed'; $detail = ''
    try {
        $null = & $Action
        if ($Reject) { $detail = "Expected rejection [$Reject] did not occur." } else { $status = 'passed' }
    } catch {
        $detail = $_.Exception.Message
        if ($Reject -and $_.Exception -is [IO.InvalidDataException] -and
            $detail.StartsWith("[$Reject]",[StringComparison]::Ordinal)) { $status = 'passed' }
    }
    $checks.Add([ordered]@{ name=$Name; status=$status; expectedRejection=$Reject; detail=$detail })
    Write-Host "$Name $status"
}
function Clone($Value) { return ($Value | ConvertTo-Json -Depth 12 | ConvertFrom-Json) }
function Save-Profiles([string]$Name, [object[]]$Entries, [int]$ExpectedCount = 2) {
    $path = Join-Path $output "$Name.json"
    ConvertTo-Json -InputObject $Entries -Depth 8 | Set-Content -LiteralPath $path -Encoding utf8
    return [pscustomobject]@{ path=$path; suite=[pscustomobject]@{ id='fixture'; profileCount=$ExpectedCount; profilesSha256=(Get-LfSha256 $path) } }
}
function Save-Trx([string]$Name, [string[]]$Names, [string[]]$Outcomes = @(), [string]$Summary = 'Completed', [int]$Total = -1) {
    $rows = [Collections.Generic.List[string]]::new()
    for ($i=0; $i -lt $Names.Count; $i++) {
        $outcome = if ($Outcomes.Count) { $Outcomes[$i] } else { 'Passed' }
        $rows.Add('<UnitTestResult testName="' + [Security.SecurityElement]::Escape($Names[$i]) + '" outcome="' + $outcome + '" />')
    }
    if ($Total -lt 0) { $Total = $Names.Count }
    $xml = '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>' +
        [string]::Join('',$rows) + '</Results><ResultSummary outcome="' + $Summary + '"><Counters total="' +
        $Total + '" executed="' + $Names.Count + '" passed="' + $Names.Count +
        '" error="0" failed="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" /></ResultSummary></TestRun>'
    $path = Join-Path $output "$Name.trx"
    [IO.File]::WriteAllText($path,$xml,[Text.UTF8Encoding]::new($false))
    return $path
}
$profiles = @(
    [pscustomobject]@{ name='A'; config='A.cfg'; kind='normal'; expected='' },
    [pscustomobject]@{ name='B'; config='B.cfg'; kind='normal'; expected='' })
foreach ($name in @('A','B')) { [IO.File]::WriteAllText((Join-Path $output "$name.cfg"),'SPECIFICATION Spec') }
$fixture = Save-Profiles 'profiles' $profiles
Check 'ReviewedProfiles' { Get-EphemeralReviewedProfiles $fixture.suite $fixture.path }
$swapped = Clone $profiles; $swapped[0].config='B.cfg'; $swapped[1].config='A.cfg'
$swapFixture = Save-Profiles 'swapped-normal-configs' $swapped
Check 'SwappedNormalConfigs' { Get-EphemeralReviewedProfiles $swapFixture.suite $swapFixture.path } 'Profiles.ConfigBinding'
$emptyFixture = Save-Profiles 'empty-profiles' @()
Check 'ZeroProfiles' { Get-EphemeralReviewedProfiles $emptyFixture.suite $emptyFixture.path } 'Profiles.Count'
$missingFixture = Save-Profiles 'missing-profile' @($profiles[0])
Check 'MissingProfile' { Get-EphemeralReviewedProfiles $missingFixture.suite $missingFixture.path } 'Profiles.Count'
$duplicateFixture = Save-Profiles 'duplicate-profile' @($profiles[0],$profiles[0])
Check 'DuplicateProfile' { Get-EphemeralReviewedProfiles $duplicateFixture.suite $duplicateFixture.path } 'Identity.DuplicateOrEmpty'
$badKind = Clone $profiles; $badKind[0].kind='NORMAL'
$kindFixture = Save-Profiles 'wrong-kind' $badKind
Check 'CaseSensitiveKind' { Get-EphemeralReviewedProfiles $kindFixture.suite $kindFixture.path } 'Profiles.Kind'
$badExpected = Clone $profiles; $badExpected[0].expected='ShouldBeEmpty'
$expectedFixture = Save-Profiles 'wrong-expectation' $badExpected
Check 'InvalidNormalExpectation' { Get-EphemeralReviewedProfiles $expectedFixture.suite $expectedFixture.path } 'Profiles.Expectation'
$wrongDigest = Clone $fixture.suite; $wrongDigest.profilesSha256='0'*64
Check 'UnreviewedManifest' { Get-EphemeralReviewedProfiles $wrongDigest $fixture.path } 'Profiles.Digest'
$registry = Get-EphemeralSuiteRegistry (Join-Path $repo 'verification/tla/ephemeral-coverage/qualification-suites.json')
$dropped = Clone $registry; $dropped.suites=@($dropped.suites | Where-Object id -CNE 'E07')
$droppedPath = Join-Path $output 'missing-suite.json'
$dropped | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $droppedPath -Encoding utf8
Check 'MissingRequiredSuite' { Get-EphemeralSuiteRegistry $droppedPath } 'Registry.Cases'
$duplicateTarget=Clone $registry
$duplicateTarget.suites[1]=Clone $duplicateTarget.suites[0]
$duplicateTarget.suites[1].id='E02'
$duplicateTargetPath=Join-Path $output 'duplicate-target.json'
$duplicateTarget | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $duplicateTargetPath -Encoding utf8
Check 'DistinctCaseWithDuplicateModelTarget' { Get-EphemeralSuiteRegistry $duplicateTargetPath } 'Registry.Target'
$model = [pscustomobject]@{
    sourceRevision='frozen'; dirtyDiffSha256='e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855'
    results=@($profiles | ForEach-Object { [pscustomobject]@{ profile=$_.name; kind=$_.kind; expected=$_.expected;
        status='passed'; exitCode=0; temporalViolation=$false; violatedProperties=@(); stateCounts='2 states generated, 2 distinct states found, 0 states left on queue' } }) }
Check 'CompleteModelEvidence' { Assert-EphemeralModelEvidence $profiles $model 0 'frozen' }
$missing = Clone $model; $missing.results=@($missing.results[0])
Check 'MissingModelResult' { Assert-EphemeralModelEvidence $profiles $missing 0 'frozen' } 'Evidence.Profiles'
$zero = Clone $model; $zero.results=@()
Check 'ZeroModelResults' { Assert-EphemeralModelEvidence $profiles $zero 0 'frozen' } 'Evidence.Profiles'
$duplicated = Clone $model; $duplicated.results=@($duplicated.results[0],$duplicated.results[0])
Check 'DuplicateModelResult' { Assert-EphemeralModelEvidence $profiles $duplicated 0 'frozen' } 'Identity.DuplicateOrEmpty'
Check 'ModelNativeFailureWithPassingRows' { Assert-EphemeralModelEvidence $profiles $model 1 'frozen' } 'Native.Exit'
$stale = Clone $model; $stale.sourceRevision='older'
Check 'StaleModelRevision' { Assert-EphemeralModelEvidence $profiles $stale 0 'frozen' } 'Evidence.Source'
$changed = Clone $model; $changed.results[0].kind='witness'
Check 'ChangedModelMetadata' { Assert-EphemeralModelEvidence $profiles $changed 0 'frozen' } 'Evidence.Metadata'
$unfinished = Clone $model; $unfinished.results[0].status='inconclusive'
Check 'InconclusiveNormal' { Assert-EphemeralModelEvidence $profiles $unfinished 0 'frozen' } 'Evidence.Normal'
$queued = Clone $model; $queued.results[0].stateCounts='3 states generated, 2 distinct states found, 1 states left on queue'
Check 'UnfinishedQueue' { Assert-EphemeralModelEvidence $profiles $queued 0 'frozen' } 'Evidence.Normal'
$witness = @([pscustomobject]@{ name='W'; config='W.cfg'; kind='witness'; expected='NotReached' })
$counterexample = Clone $model
$counterexample.results=@([pscustomobject]@{ profile='W'; kind='witness'; expected='NotReached'; status='expected-counterexample'; exitCode=12; temporalViolation=$false; violatedProperties=@('NotReached'); stateCounts='' })
Check 'ExactCounterexample' { Assert-EphemeralModelEvidence $witness $counterexample 0 'frozen' }
foreach($wrongExit in @(1,13)) {
    $wrongNative=Clone $counterexample; $wrongNative.results[0].exitCode=$wrongExit
    Check ('WrongInvariantNativeExit-'+$wrongExit) { Assert-EphemeralModelEvidence $witness $wrongNative 0 'frozen' } 'Evidence.Counterexample'
}
foreach($badTemporal in @($null,0)) {
    $invalidTemporal=Clone $counterexample; $invalidTemporal.results[0].temporalViolation=$badTemporal
    $label=if($null -eq $badTemporal){'Null'}else{'Zero'}
    Check ('MalformedTemporalFlag-'+$label) { Assert-EphemeralModelEvidence $witness $invalidTemporal 0 'frozen' } 'Evidence.Metadata'
}
$bothViolations=Clone $counterexample; $bothViolations.results[0].temporalViolation=$true
Check 'MixedInvariantAndTemporalViolation' { Assert-EphemeralModelEvidence $witness $bothViolations 0 'frozen' } 'Evidence.Counterexample'
$normalTemporal=Clone $model; $normalTemporal.results[0].temporalViolation=$true
Check 'TemporalViolationCannotPassNormal' { Assert-EphemeralModelEvidence $profiles $normalTemporal 0 'frozen' } 'Evidence.Normal'
$wrongViolation = Clone $counterexample; $wrongViolation.results[0].violatedProperties=@('TypeAndReachability')
Check 'UnrelatedViolation' { Assert-EphemeralModelEvidence $witness $wrongViolation 0 'frozen' } 'Evidence.Counterexample'
$wrongCase = Clone $counterexample; $wrongCase.results[0].violatedProperties=@('notreached')
Check 'CaseSensitiveViolation' { Assert-EphemeralModelEvidence $witness $wrongCase 0 'frozen' } 'Evidence.Counterexample'
$one = Save-Trx 'passed' @('Required.One')
Check 'PassedTrx' { Assert-EphemeralTrx $one @('Required.One') 0 }
$extra = Save-Trx 'additional-passed' @('Required.One','Additional.New')
Check 'AdditionalPassingRowsAllowed' { $r=Assert-EphemeralTrx $extra @('Required.One') 0; if($r.extraPassed -ne 1){throw 'Additional passing row was not counted.'} }
$empty = Save-Trx 'zero-rows' @()
Check 'ZeroTestRows' { Assert-EphemeralTrx $empty @('Required.One') 0 } 'Trx.Empty'
$absent = Save-Trx 'missing-required' @('Other.One')
Check 'MissingRequiredTest' { Assert-EphemeralTrx $absent @('Required.One') 0 } 'Trx.Missing'
$caseRow = Save-Trx 'case-changed-name' @('required.one')
Check 'CaseSensitiveTestIdentity' { Assert-EphemeralTrx $caseRow @('Required.One') 0 } 'Trx.Missing'
$skip = Save-Trx 'skipped' @('Required.One') @('NotExecuted')
Check 'SkippedTest' { Assert-EphemeralTrx $skip @('Required.One') 0 } 'Trx.Outcome'
$failure = Save-Trx 'failed-row' @('Required.One') @('Failed')
Check 'FailedTest' { Assert-EphemeralTrx $failure @('Required.One') 0 } 'Trx.Outcome'
$dup = Save-Trx 'duplicate-row' @('Required.One','Required.One')
Check 'DuplicateTestIdentity' { Assert-EphemeralTrx $dup @('Required.One') 0 } 'Identity.DuplicateOrEmpty'
foreach ($summary in @('Aborted','Failed')) {
    $badRun = Save-Trx ($summary.ToLowerInvariant()+'-passing-rows') @('Required.One') @() $summary
    Check ($summary+'RunWithPassingRows') { Assert-EphemeralTrx $badRun @('Required.One') 0 } 'Trx.Summary'
}
$badCounters = Save-Trx 'wrong-total' @('Required.One') @() 'Completed' 2
Check 'InconsistentRunCounters' { Assert-EphemeralTrx $badCounters @('Required.One') 0 } 'Trx.Counters'
foreach($counter in @('notRunnable','warning','completed','inProgress','pending')) {
    $path=Save-Trx ('nonzero-'+$counter) @('Required.One')
    [xml]$dirtyCounters=[IO.File]::ReadAllText($path)
    $dirtyCounters.SelectSingleNode('//*[local-name()="Counters"]').SetAttribute($counter,'1')
    $dirtyCounters.Save($path)
    Check ('NonzeroOutcomeCounter-'+$counter) { Assert-EphemeralTrx $path @('Required.One') 0 } 'Trx.Counters'
}
Check 'RealNativeFailure' {
    $code = Invoke-EphemeralNative ([Environment]::ProcessPath) @('-NoProfile','-NonInteractive','-Command','exit 7') $repo (Join-Path $output 'native-exit7.log')
    if($code -ne 7){throw "Wrong native exit $code."}
    Assert-EphemeralTrx $one @('Required.One') $code
} 'Native.Exit'
$freshPath=Join-Path $output 'fresh-output'
Check 'FreshOutput' { New-EphemeralEvidenceDirectory $freshPath }
[IO.File]::WriteAllText((Join-Path $freshPath 'old-passed.json'),'{"status":"passed"}')
Check 'StaleOutput' { New-EphemeralEvidenceDirectory $freshPath } 'Output.Exists'
. (Join-Path $PSScriptRoot 'Test-HistoricalWaitQualification.ps1')
$runnerPath=Join-Path $PSScriptRoot 'Invoke-TlaModelCheck.ps1'
Check 'CurrentReviewedCaptureSection' { Get-HistoricalCheckerBody $runnerPath -AuthenticateCaptureRegion }
$badCapture=[IO.File]::ReadAllText($runnerPath).Replace('$hashes = @(','$TimeoutSeconds = 1'+([char]10)+'$hashes = @(')
$badCapturePath=Join-Path $output 'budget-assignment-in-capture.ps1'
[IO.File]::WriteAllText($badCapturePath,$badCapture,[Text.UTF8Encoding]::new($false))
Check 'HiddenBudgetChangeInCaptureSection' { Get-HistoricalCheckerBody $badCapturePath -AuthenticateCaptureRegion } 'History.CaptureHash'
$result = [ordered]@{ status=if(@($checks | Where-Object status -CNE 'passed').Count){'failed'}else{'passed'};
    sourceRevision=(& git -C $repo rev-parse HEAD); moduleSha256=(Get-FileHash (Join-Path $PSScriptRoot 'EphemeralQualification.psm1')).Hash; checks=@($checks) }
$result | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $output 'self-test-results.json') -Encoding utf8
if ($result.status -ne 'passed') { throw 'Qualification validator rejection tests failed.' }
Write-Host "$($checks.Count) independent validator checks passed."
