# Standalone historical compatibility requires unchanged semantic inputs and checker body.
# D07 intentionally changes numbered inputs/negative classification and instead qualifies
# the existing 12 broad companion cells freshly; no historical pass is inferred here.
[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
function Get-HistoricalCheckerBody([string]$Path,[switch]$AuthenticateCaptureRegion) {
    $lf=([char]10).ToString()
    $text=[IO.File]::ReadAllText($Path).Replace([Environment]::NewLine,$lf).Replace([char]13,[char]10)
    $start=$text.IndexOf('$sourceFiles = @(',[StringComparison]::Ordinal)
    $end=$text.IndexOf('$hashes = @(',[StringComparison]::Ordinal)
    if($start -lt 0 -or $end -le $start -or
       $text.IndexOf('$sourceFiles = @(',$start+1,[StringComparison]::Ordinal) -ge 0 -or
       $text.IndexOf('$hashes = @(',$end+1,[StringComparison]::Ordinal) -ge 0) {
        throw [IO.InvalidDataException]::new('[History.Boundary] Unrecognized source-capture boundary.')
    }
    if($AuthenticateCaptureRegion) {
        $region=$text.Substring($start,$end-$start)
        $hash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($region))).ToLowerInvariant()
        if($hash -cne '671b3286ddb16caf24cbc38ddb4157be58f4e7bb9722f42fece8e143620168b6') {
            throw [IO.InvalidDataException]::new('[History.CaptureHash] The reviewed source capture code changed; review it before excluding bookkeeping.')
        }
    }
    return $text.Substring(0,$start) + '<reviewed-source-capture-section>' + $text.Substring($end)
}
if($MyInvocation.InvocationName -eq '.'){return}
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if(!$OutputDirectory){$OutputDirectory='.codex-run/wait-compatibility/'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')}
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$qualification='66f0bc15d5f29c977a669a755ecf2ef2ac7804ac'
$evidencePath=Join-Path $repo 'verification/tla/ephemeral-coverage/E06-evidence.json'
if((Get-LfSha256 $evidencePath) -cne '6f5092975ffc953279c9eddd145002e6c3591a87c18d71ef252a25a2f0475b88') {
    throw 'The historical-input authority must retain its reviewed E06 bytes.'
}
$evidence=[IO.File]::ReadAllText($evidencePath) | ConvertFrom-Json
$inputs=@($evidence.historicalWaitInputs)
if($inputs.Count -ne 41 -or $evidence.historicalWaitQualificationCommit -cne $qualification){throw 'Wrong historical qualification authority.'}
$checks=[Collections.Generic.List[object]]::new()
$index=0
function Read-OldBlob([string]$Path) {
    $script:index++
    $file=Join-Path $output ("blob-"+$script:index+".txt")
    $exitCode=Invoke-EphemeralNative 'git' @('-C',$repo,'show',($qualification+':'+$Path)) $repo $file
    if($exitCode -ne 0){throw "Cannot read historical '$Path'."}
    return $file
}
foreach($entry in $inputs) {
    $old=Read-OldBlob $entry.path
    $current=Join-Path $repo $entry.path
    $oldHash=Get-LfSha256 $old
    $currentHash=Get-LfSha256 $current
    if($oldHash -ine $entry.normalizedSha256 -or $currentHash -ine $oldHash){throw "Historical semantic input changed: '$($entry.path)'."}
    $checks.Add(@{ path=$entry.path; normalizedSha256=$currentHash; classification='unchanged-semantic-input' })
}
foreach($path in @('verification/tla/toolchain.json','scripts/verification/Initialize-TlaTools.ps1')) {
    $old=Read-OldBlob $path
    $currentHash=Get-LfSha256 (Join-Path $repo $path)
    if($currentHash -ine (Get-LfSha256 $old)){throw "Historical bootstrap/tool pin changed: '$path'."}
    $checks.Add(@{ path=$path; normalizedSha256=$currentHash; classification='unchanged-bootstrap-and-tool-pins' })
}
$runner='scripts/verification/Invoke-TlaModelCheck.ps1'
$old=Read-OldBlob $runner
$current=Join-Path $repo $runner
$oldBody=Get-HistoricalCheckerBody $old
$newBody=Get-HistoricalCheckerBody $current -AuthenticateCaptureRegion
if($oldBody -cne $newBody){throw 'Checker execution/classification changed since historical qualification; fresh review/proof is required.'}
$bodyHash=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($newBody))).ToLowerInvariant()
$checks.Add(@{ path=$runner; historicalFullSha256=(Get-LfSha256 $old); currentFullSha256=(Get-LfSha256 $current);
    authenticatedCurrentCaptureSha256='671b3286ddb16caf24cbc38ddb4157be58f4e7bb9722f42fece8e143620168b6';
    executionAndClassificationSha256=$bodyHash; classification='source-capture-bookkeeping-only-difference' })
$record=[ordered]@{ status='passed'; historicalQualificationCommit=$qualification;
    sourceRevision=(& git -C $repo rev-parse HEAD); checks=@($checks);
    scope='Historical twelve observer/profile searches retained; no new full-bound execution and no C# refinement claim. Original six joint searches remain inconclusive.' }
$record | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'historical-compatibility.json') -Encoding utf8
Write-Host '41 semantic inputs, bootstrap/tool pins and checker execution match the historical qualification; source capture differences classified separately.'
