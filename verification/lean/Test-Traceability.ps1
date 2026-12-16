[CmdletBinding()]
param([string]$Map = (Join-Path $PSScriptRoot 'TRACEABILITY.md'))

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$spec = "$repo/openspec/changes/verify-dag-execution-contract/specs"
$requirements = @{
    Deadline = @("$repo/openspec/specs/durable-runtime/spec.md", 'Workflow and step deadlines survive restart')
    Publish = @("$repo/openspec/specs/durable-runtime/spec.md", 'Durable publish uses the transactional outbox')
    Inbox = @("$repo/openspec/specs/durable-runtime/spec.md", 'Pending inbox matching is atomic and ordered')
    Lease = @("$repo/openspec/specs/durable-runtime/spec.md", 'Durable leases are lexical occurrence-owned obligations')
    Governance = @("$repo/openspec/specs/durable-runtime/spec.md", 'Durable resource governance is one serialized provider aggregate')
    Checkpoint = @("$repo/openspec/specs/durable-runtime/spec.md", 'Coherent execution loads bind versioned checkpoint positions')
    Visit = @("$repo/openspec/specs/durable-runtime/spec.md", 'Step operation identity survives replay')
    Progression = @("$repo/openspec/specs/durable-runtime/spec.md", 'Durable DAG progression is runtime owned')
    Fresh = @("$spec/durable-persistence-and-outbox/spec.md", 'DAG cancellation separates new appends from replay')
    Admission = @("$spec/dag-execution-verification/spec.md", 'Integrated execution preserves admission authority')
    Outcomes = @("$spec/dag-execution-verification/spec.md", 'Committed outcomes survive cancellation and recovery')
}
$files = @(Get-ChildItem "$repo/verification/engines/AppendProperties","$repo/src","$repo/tests","$PSScriptRoot/Compare","$repo/verification/engines/RecoveryProperties","$repo/verification/engines/CommitRecovery","$repo/verification/engines/PolicyProperties","$repo/verification/engines/ConfirmationProperties","$repo/verification/engines/PageProperties","$repo/verification/engines/StorageProperties" -Recurse -File -Filter '*.cs' |
    Where-Object { $_.FullName -notmatch '[/\\](bin|obj)[/\\]' })
function Assert-Method([string]$symbol, [bool]$production) {
    $name, $method = $symbol -split '\.(?=[^.]+$)', 2
    $matchesFound = @($files | Where-Object {
        $_.BaseName -ceq $name -and ($_.FullName.StartsWith((Join-Path $repo 'src') + [IO.Path]::DirectorySeparatorChar) -eq $production)
    } | Where-Object {
        Select-String -LiteralPath $_.FullName -CaseSensitive -Quiet -Pattern (
            '^\s*(public|private|internal|protected|static)\s+[^=;{}]*?\s+' + [regex]::Escape($method) + '\s*\(')
    })
    if ($matchesFound.Count -ne 1) { throw "Expected one method for $symbol, found $($matchesFound.Count)" }
}

$audit = Get-Content -Raw "$PSScriptRoot/Checks.lean"
$proofs = @{}
foreach ($module in Get-ChildItem "$PSScriptRoot/Orca/*.lean") {
    $ns = (Select-String '^namespace Orca\.(\w+)' $module.FullName).Matches[0].Groups[1].Value
    foreach ($thm in Select-String '^theorem (\w+)' $module.FullName) {
        $proof = "$ns.$($thm.Matches[0].Groups[1].Value)"
        if ($audit -cnotmatch ('``Orca\.' + [regex]::Escape($proof) + '(?=,|\])')) {
            throw "Missing transitive axiom audit for $proof"
        }
        $proofs[$proof] = $true
    }
}
$rows = @(Get-Content -LiteralPath $Map | Where-Object { $_ -match '^\| G\d+' })
$index = 0
foreach ($row in $rows) {
    $index++
    $cells = @($row.Trim('|').Split('|') | ForEach-Object { $_.Trim() })
    if ($cells.Count -ne 6 -or $cells[0] -cne ('G{0:d2}' -f $index) -or $cells -contains '') {
        throw "Incomplete or misnumbered evidence row $row"
    }
    $id, $req, $claim, $proof, $implementation, $test = $cells
    if ($req -cmatch '^CP-\d{3}$') {
        $path = "$repo/docs/specs/08-requirements-composition.md"
        $pattern = "^### $req "
    } else {
        if (!$requirements.ContainsKey($req)) { throw "Unknown requirement $req" }
        $path, $title = $requirements[$req]
        $pattern = '^### Requirement: ' + [regex]::Escape($title) + '$'
    }
    if (!(Select-String -LiteralPath $path -Pattern $pattern -CaseSensitive -Quiet)) { throw "Missing requirement $req" }
    if ($proofs.Keys -cnotcontains $proof) { throw "Missing theorem $proof" }
    Assert-Method $implementation $true
    Assert-Method $test $false
}
if ($index -ne 53) { throw 'Incomplete guarantee inventory' }
Write-Host "Resolved $index evidence rows and $($proofs.Count) audited theorem declarations."
