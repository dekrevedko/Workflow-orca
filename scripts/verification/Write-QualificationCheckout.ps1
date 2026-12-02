param([Parameter(Mandatory)][string]$OutputPath,[switch]$AllowIntegratedMerge)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$source=(& git rev-parse HEAD).Trim()
if($LASTEXITCODE -ne 0){throw 'Git source identity unavailable'}
$tree=(& git rev-parse 'HEAD^{tree}').Trim()
$event=$null
if($env:GITHUB_EVENT_PATH){$event=Get-Content $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json}
$pr=$null
if($event -and $event.PSObject.Properties.Name -contains 'pull_request'){$pr=$event.pull_request}
$head=if($pr){[string]$pr.head.sha}else{[string]$env:GITHUB_SHA}
$base=if($pr){[string]$pr.base.sha}else{$null}
$merge=if($pr){[string]$pr.merge_commit_sha}else{$null}
$expected=if($AllowIntegratedMerge){[string]$env:GITHUB_SHA}else{$head}
if($env:GITHUB_ACTIONS -eq 'true'){
    if(!$event -or !$env:GITHUB_RUN_ID -or !$env:GITHUB_RUN_ATTEMPT -or $head -notmatch '^[0-9a-fA-F]{40}$' -or $expected -notmatch '^[0-9a-fA-F]{40}$') { throw 'Complete GitHub event and expected checkout identity required' }
    if($pr -and $base -notmatch '^[0-9a-fA-F]{40}$'){throw 'PR base identity missing'}
}
if($expected -and $source -cne $expected){throw "Checkout $source differs from expected $expected"}
$target=[IO.Path]::GetFullPath($OutputPath)
$parent=Split-Path $target -Parent
New-Item -ItemType Directory -Path $parent -Force | Out-Null
[ordered]@{sourceRevision=$source;sourceTree=$tree;eventName=$env:GITHUB_EVENT_NAME;eventCandidate=$head;expectedCheckout=$expected;baseRevision=$base;syntheticMergeRevision=$merge;allowIntegratedMerge=[bool]$AllowIntegratedMerge;workflowRunId=$env:GITHUB_RUN_ID;workflowAttempt=$env:GITHUB_RUN_ATTEMPT} | ConvertTo-Json -Depth 5 | Set-Content $target -Encoding utf8NoBOM
Write-Output "Qualified checkout $source tree $tree."
