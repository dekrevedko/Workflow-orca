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
if((Get-LfSha256 $fixturePath) -cne 'c8776cd6447df096308eb8de52f33753023399e62c800b74d32a626f212154cd'){throw 'Exact reviewed Hosting inventory changed'}
$fixture=Get-Content $fixturePath -Raw | ConvertFrom-Json
if($fixture.schemaVersion -ne 1 -or $fixture.fullCount -ne 175 -or $fixture.nonDockerCount -ne 165 -or $fixture.dockerCount -ne 10){throw 'Unknown ordinary Hosting inventory'}
if(@($fixture.names).Count -ne 175 -or @($fixture.nonDockerNames).Count -ne 165 -or @($fixture.dockerNames).Count -ne 10 -or @($fixture.excludedExplicitNames).Count -ne 60 -or @($fixture.excludedExplicitMethods).Count -ne 23){throw 'Incomplete exact inventory'}
$all=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.names,[StringComparer]::Ordinal)
$nonDocker=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.nonDockerNames,[StringComparer]::Ordinal)
$docker=[Collections.Generic.HashSet[string]]::new([string[]]$fixture.dockerNames,[StringComparer]::Ordinal)
if($all.Count -ne 175 -or $nonDocker.Count -ne 165 -or $docker.Count -ne 10 -or $nonDocker.Overlaps($docker)){throw 'Duplicate or overlapping ordinary routing'}
$union=[Collections.Generic.HashSet[string]]::new($nonDocker,[StringComparer]::Ordinal)
$union.UnionWith($docker)
if(!$union.SetEquals($all)){throw 'Ordinary routing leaves missing cases'}
foreach($input in $fixture.sourceInputs){
    $text=[IO.File]::ReadAllText((Join-Path $repo $input.path)).Replace("`r`n","`n")
    $sha=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text))).ToLowerInvariant()
    if($sha -cne $input.sha256){throw "Unreviewed Hosting contributing source: $($input.path)"}
}
$filters=@($fixture.excludedExplicitMethods | ForEach-Object { 'FullyQualifiedName!='+$_ })
if($Lane -ceq 'NonDocker'){$filters+=@('RequiresDocker!=true');$expected=[string[]]$fixture.nonDockerNames}
elseif($Lane -ceq 'Docker'){$filters+=@('RequiresDocker=true');$expected=[string[]]$fixture.dockerNames}
else{$expected=[string[]]$fixture.names}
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
[ordered]@{status='passed';sourceRevision=$source;sourceTree=(& git rev-parse 'HEAD^{tree}').Trim();lane=$Lane;total=$expected.Count;names=$expected;excludedExplicitRows=60;native=$commands;fixtureSha256=(Get-FileHash $fixturePath).Hash.ToLowerInvariant();trxSha256=(Get-FileHash (Join-Path $output 'runtime.trx')).Hash.ToLowerInvariant()} | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $output 'qualification.json') -Encoding utf8NoBOM
Write-Output "$Lane ordinary Hosting qualified exactly $($expected.Count) rows, with no explicit or skipped credit."
