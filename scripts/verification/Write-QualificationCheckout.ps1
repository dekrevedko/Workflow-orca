param([Parameter(Mandatory)][string]$OutputPath,[switch]$AllowIntegratedMerge,[string]$CheckoutReleaseSource)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$event=$null
if($env:GITHUB_EVENT_PATH){$event=Get-Content $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json}
if($CheckoutReleaseSource){
    if($env:GITHUB_ACTIONS -cne 'true' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
       $env:GITHUB_REF -cne 'refs/heads/master' -or $CheckoutReleaseSource -cnotmatch '^[a-f0-9]{40}$' -or
       !$env:GITHUB_RUN_ID -or !$env:GITHUB_RUN_ATTEMPT -or !$event -or
       !$event.PSObject.Properties['inputs'] -or !$event.inputs.PSObject.Properties['source-commit'] -or
       $event.inputs.'source-commit' -cne $CheckoutReleaseSource){
        throw 'Pinned release source requires the exact source-commit input of a master dispatch'
    }
    $control=& git rev-parse HEAD
    if($LASTEXITCODE -ne 0 -or $control -cne $env:GITHUB_SHA){throw 'Release workflow checkout differs from the dispatch revision'}
    $dirty=& git status --porcelain
    if($LASTEXITCODE -ne 0 -or $dirty){throw 'Release source selection requires a clean checkout'}
    $objectType=& git cat-file -t $CheckoutReleaseSource
    if($LASTEXITCODE -ne 0 -or $objectType -cne 'commit'){throw 'Release source must identify a commit'}
    & git merge-base --is-ancestor $CheckoutReleaseSource $control
    if($LASTEXITCODE -ne 0){throw 'Release source must be an ancestor of the master dispatch revision'}
    & git switch --detach $CheckoutReleaseSource
    if($LASTEXITCODE -ne 0){throw 'Cannot check out the exact release source'}
}
$source=(& git rev-parse HEAD).Trim()
if($LASTEXITCODE -ne 0){throw 'Git source identity unavailable'}
$tree=(& git rev-parse 'HEAD^{tree}').Trim()
if($LASTEXITCODE -ne 0){throw 'Git tree identity unavailable'}
$pr=$null
if($event -and $event.PSObject.Properties.Name -contains 'pull_request'){$pr=$event.pull_request}
$head=if($pr){[string]$pr.head.sha}else{[string]$env:GITHUB_SHA}
$base=if($pr){[string]$pr.base.sha}else{$null}
$merge=if($pr){[string]$pr.merge_commit_sha}else{$null}
$expected=if($CheckoutReleaseSource){$CheckoutReleaseSource}elseif($AllowIntegratedMerge){[string]$env:GITHUB_SHA}else{$head}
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
