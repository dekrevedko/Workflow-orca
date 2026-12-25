param(
    [Parameter(Mandatory)][ValidateSet('All','NonDocker','Docker')][string]$Lane,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$NoBuild,
    [switch]$CollectCoverage
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if((Get-Location).Path -cne $repo){throw 'Run from the repository root'}
$source=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$fixturePath=Join-Path $repo 'verification/tla/durable-coverage/probes/D07/expected-HostingOrdinary.json'
$predecessorSha = Get-LfSha256 $fixturePath
if($predecessorSha -cne '554c6db13825918201a57c1f6d220ac26f2f5e66e7e2564eeba7ef50554b5528'){throw 'Exact reviewed Hosting inventory changed'}
$fixture=Get-Content $fixturePath -Raw | ConvertFrom-Json
if($fixture.schemaVersion -ne 1 -or $fixture.fullCount -ne 177 -or $fixture.nonDockerCount -ne 167 -or $fixture.dockerCount -ne 10){throw 'Unknown ordinary Hosting inventory'}
if(@($fixture.names).Count -ne 177 -or @($fixture.nonDockerNames).Count -ne 167 -or @($fixture.dockerNames).Count -ne 10 -or @($fixture.excludedExplicitNames).Count -ne 60 -or @($fixture.excludedExplicitMethods).Count -ne 23){throw 'Incomplete exact inventory'}
$all=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.names,[StringComparer]::Ordinal)
$nonDocker=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.nonDockerNames,[StringComparer]::Ordinal)
$docker=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.dockerNames,[StringComparer]::Ordinal)
if($all.Count -ne 177 -or $nonDocker.Count -ne 167 -or $docker.Count -ne 10 -or $nonDocker.Overlaps($docker)){throw 'Duplicate or overlapping ordinary routing'}
$union=[Collections.Generic.HashSet[string]]::new($nonDocker,[StringComparer]::Ordinal)
$union.UnionWith($docker)
if(!$union.SetEquals($all)){throw 'Ordinary routing leaves missing cases'}
# Preserve the historical discovery above. Apply the reviewed non-Docker theory
# expansion and new ordinary rows, keeping process-only cases excluded.
$successorPath = Join-Path $repo 'verification/tla/durable-coverage/probes/D07/hosting-ownership-successor.json'
$successorSha = Get-LfSha256 $successorPath
if ($successorSha -cne '96e919abc6cefcbbb233ec36e754b312964ad4691f6498df7171e336e77555b2') {
    throw 'Unreviewed Hosting ownership projection.'
}
$successor = Get-Content $successorPath -Raw | ConvertFrom-Json
if ($successor.schemaVersion -ne 1 -or $successor.predecessorSha256 -cne $predecessorSha -or
    @($fixture.sourceInputs).Count -ne 65 -or @($successor.replacements).Count -ne 28 -or
    @($successor.additions).Count -ne 12 -or @($successor.explicitAdditions).Count -ne 2) {
    throw 'Unknown Hosting source or explicit process inventory.'
}
$policy = $successor.hostPolicy
if (@($policy.replacements).Count -ne 7 -or @($policy.additions).Count -ne 2 -or
    @($policy.ordinaryAdditions).Count -ne 14) {
    throw 'Unknown Hosting policy projection.'
}
# Check each replacement against its own predecessor, including ownership additions
# that became inputs to the policy tests. Only the final digests describe this tree.
$inputs = $fixture.sourceInputs
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($projection in @($successor, $policy)) {
    $paths.Clear()
    foreach ($change in $projection.replacements) {
        $old = @($inputs | Where-Object { $_.path -ceq $change.path })
        if ($old.Count -ne 1 -or $old[0].sha256 -cne $change.predecessorSha256 -or !$paths.Add($change.path)) {
            throw "Ambiguous Hosting source successor for $($change.path)"
        }
        $old[0].sha256 = $change.sha256
    }
    $inputs += $projection.additions
}
$paths.Clear()
foreach ($input in $inputs) {
    if (!$paths.Add($input.path)) { throw "Duplicate Hosting input: $($input.path)" }
    $text=[IO.File]::ReadAllText((Join-Path $repo $input.path)).Replace("`r`n","`n")
    $sha=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
    if($sha -cne $input.sha256){throw "Unreviewed Hosting contributing source: $($input.path)"}
}
$expansion = $successor.ordinaryExpansion
if (!$nonDocker.Remove($expansion.method) -or !$all.Remove($expansion.method) -or
    @($expansion.cases).Count -ne 4 -or @($successor.ordinaryAdditions).Count -ne 18) {
    throw 'Unknown ordinary Hosting case expansion.'
}
foreach ($row in $expansion.cases) {
    if (!$row.StartsWith($expansion.method + '(', [StringComparison]::Ordinal)) {
        throw "Unexpected Hosting theory case: $row"
    }
}
foreach ($row in ($expansion.cases + $successor.ordinaryAdditions)) {
    if (!$all.Add($row) -or !$nonDocker.Add($row)) { throw "Duplicate Hosting case: $row" }
}
if ($all.Count -ne 198 -or $nonDocker.Count -ne 188 -or $nonDocker.Overlaps($docker)) {
    throw 'Unreviewed Hosting routing.'
}
foreach ($row in $policy.ordinaryAdditions) {
    if (!$all.Add($row) -or !$nonDocker.Add($row)) { throw "Duplicate Hosting policy case: $row" }
}
if ($all.Count -ne 212 -or $nonDocker.Count -ne 202 -or $nonDocker.Overlaps($docker)) {
    throw 'Unreviewed Hosting policy routing.'
}
$excludedRows = [Collections.Generic.HashSet[string]]::new([string[]]$fixture.excludedExplicitNames,[StringComparer]::Ordinal)
$excludedMethods = [Collections.Generic.HashSet[string]]::new([string[]]$fixture.excludedExplicitMethods,[StringComparer]::Ordinal)
foreach ($group in $successor.explicitAdditions) {
    if (!$excludedMethods.Add($group.method) -or @($group.names).Count -ne 2) {
        throw "Invalid explicit method: $($group.method)"
    }
    foreach ($row in $group.names) {
        if (!$row.StartsWith($group.method+'(', [StringComparison]::Ordinal) -or !$excludedRows.Add($row)) {
            throw "Invalid explicit case: $row"
        }
    }
}
foreach ($method in $successor.explicitFacts) {
    if (!$excludedMethods.Add($method) -or !$excludedRows.Add($method)) {
        throw "Duplicate explicit Hosting fact: $method"
    }
}
if ($excludedRows.Count -ne 67 -or $excludedMethods.Count -ne 28 -or $all.Overlaps($excludedRows)) {
    throw 'Explicit Hosting cases must remain disjoint from the ordinary inventory.'
}
$filters=@($excludedMethods | ForEach-Object { 'FullyQualifiedName!='+$_ })
if($Lane -ceq 'NonDocker'){$filters+=@('RequiresDocker!=true');$expected=[string[]]$nonDocker}
elseif($Lane -ceq 'Docker'){$filters+=@('RequiresDocker=true');$expected=[string[]]$fixture.dockerNames}
else{$expected=[string[]]$all}
$project='tests/OrcaCore.Hosting.Tests'
$commands=@()
if(!$NoBuild){
    $args=@('build',$project,'-c','Release','-warnaserror','--nologo')
    $code=Invoke-EphemeralNative 'dotnet' $args $repo (Join-Path $output 'build.log') 1200
    $commands+=[ordered]@{stage='build';nativeExit=$code;arguments=$args}
    if($code -ne 0){throw 'Ordinary Hosting build failed'}
}
$args=@('test',$project,'-c','Release','--no-build','--no-restore','--filter',($filters -join '&'),'--logger','trx;LogFileName=runtime.trx','--results-directory',$output,'--nologo')
if($CollectCoverage){$args+=@('--collect:XPlat Code Coverage')}
$code=Invoke-EphemeralNative 'dotnet' $args $repo (Join-Path $output 'runtime.log') 1200
$commands+=[ordered]@{stage='test';nativeExit=$code;arguments=$args}
$summary=Assert-EphemeralTrx (Join-Path $output 'runtime.trx') $expected $code
if($summary.total -ne $expected.Count -or $summary.extraPassed -ne 0){throw 'Extra ordinary or hidden explicit rows are not accepted'}
if((Assert-EphemeralRepositoryClean $repo) -cne $source){throw 'Frozen source changed'}
[ordered]@{status='passed';sourceRevision=$source;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;total=$expected.Count;names=$expected;excludedExplicitRows=$excludedRows.Count;ownershipProjectionSha256=$successorSha;native=$commands;fixtureSha256=(Get-FileHash $fixturePath).Hash.ToLowerInvariant();trxSha256=(Get-FileHash (Join-Path $output 'runtime.trx')).Hash.ToLowerInvariant()} | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $output 'qualification.json') -Encoding utf8NoBOM
Write-Output "$Lane ordinary Hosting qualified exactly $($expected.Count) rows, with no explicit or skipped credit."
