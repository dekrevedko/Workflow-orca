[CmdletBinding()]
param([string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Import-Module (Join-Path $PSScriptRoot 'EphemeralQualification.psm1') -Force
$script:GitHubGlobCache=[Collections.Generic.Dictionary[string,regex]]::new([StringComparer]::Ordinal)
function Test-EphemeralGitHubGlob([string]$Path,[string]$Pattern) {
    # Only the maintained positive literal/*/** grammar is supported; '*' never crosses '/'.
    if($script:GitHubGlobCache.ContainsKey($Pattern)){return $script:GitHubGlobCache[$Pattern].IsMatch($Path)}
    if($Pattern -match '[?!\[\]{}\\]'){throw [IO.InvalidDataException]::new('[Routing.Glob] Unsupported GitHub glob syntax.')}
    if($Pattern.Contains('**') -and (!$Pattern.EndsWith('/**',[StringComparison]::Ordinal) -or
        $Pattern.Substring(0,$Pattern.Length-3).Contains('**'))) {
        throw [IO.InvalidDataException]::new('[Routing.Glob] Only a trailing whole-subtree /** is supported.')
    }
    $expression=[Text.StringBuilder]::new('^')
    for($i=0;$i -lt $Pattern.Length;$i++) {
        if($Pattern[$i] -eq '*') {
            if($i+1 -lt $Pattern.Length -and $Pattern[$i+1] -eq '*') {
                $null=$expression.Append('.*');$i++
            } else { $null=$expression.Append('[^/]*') }
        } else { $null=$expression.Append([regex]::Escape($Pattern[$i].ToString())) }
    }
    $null=$expression.Append('$')
    $compiled=[regex]::new($expression.ToString(),[Text.RegularExpressions.RegexOptions]::CultureInvariant)
    $script:GitHubGlobCache.Add($Pattern,$compiled)
    return $compiled.IsMatch($Path)
}
function Get-EphemeralTriggerPaths([string]$Text,[string]$Event) {
    # The maintained workflows intentionally use positive literal lists, without aliases/negations.
    $lf=([char]10).ToString()
    $Text=$Text.Replace([Environment]::NewLine,$lf).Replace([char]13,[char]10)
    $on=[regex]::Match($Text,'(?ms)^on:\s*\n(?<body>.*?)(?=^\S|\z)')
    if(!$on.Success){throw [IO.InvalidDataException]::new('[Routing.Event] Missing literal on block.')}
    $block=[regex]::Match($on.Groups['body'].Value,'(?ms)^  '+[regex]::Escape($Event)+':\s*\n(?<body>.*?)(?=^  [A-Za-z_][A-Za-z0-9_-]*:|\z)')
    if(!$block.Success){throw [IO.InvalidDataException]::new("[Routing.Event] Missing event $Event.")}
    if($Event -ceq 'push' -and $block.Groups['body'].Value -cnotmatch '(?m)^    branches: \[master\]$') {
        throw [IO.InvalidDataException]::new('[Routing.Branch] Push must include the reviewed master branch.')
    }
    $paths=[regex]::Match($block.Groups['body'].Value,'(?ms)^    paths:\s*\n(?<paths>.*?)(?=^    \S|\z)')
    if(!$paths.Success){throw [IO.InvalidDataException]::new("[Routing.Paths] Missing paths for $Event.")}
    $result=[Collections.Generic.List[string]]::new()
    foreach($line in $paths.Groups['paths'].Value.Split([char]10)) {
        if([string]::IsNullOrWhiteSpace($line)){continue}
        $item=[regex]::Match($line,"^      - '([^']+)'$")
        if(!$item.Success -or $item.Groups[1].Value.StartsWith('!')) {
            throw [IO.InvalidDataException]::new("[Routing.Syntax] Audit requires positive quoted literal path lists.")
        }
        $result.Add($item.Groups[1].Value)
    }
    return $result.ToArray()
}
function Assert-EphemeralEventCoverage([string]$Text,[string[]]$RequiredPaths) {
    foreach($eventName in @('pull_request','push')) {
        $patterns=@(Get-EphemeralTriggerPaths $Text $eventName)
        foreach($pattern in $patterns){$null=Test-EphemeralGitHubGlob '' $pattern}
        foreach($path in $RequiredPaths) {
            $covered=$false
            foreach($pattern in $patterns) { if(Test-EphemeralGitHubGlob $path $pattern){$covered=$true;break} }
            if(!$covered) {
                throw [IO.InvalidDataException]::new("[Routing.Uncovered] $eventName does not trigger for '$path'.")
            }
        }
    }
}
function Assert-EphemeralMatrixCommand([string]$Text) {
    $expression='$'+'{{ matrix.case }}'
    $wanted="        run: ./scripts/verification/Invoke-EphemeralProtocolQualification.ps1 -Case '"+$expression+"' -OutputDirectory .codex-run/ephemeral-protocol"
    if(@($Text.Split([char]10) | Where-Object { $_.TrimEnd([char]13) -ceq $wanted }).Count -ne 1) {
        throw [IO.InvalidDataException]::new('[Routing.CommandBinding] The matrix must invoke its own case, exactly once.')
    }
}
if($MyInvocation.InvocationName -eq '.'){return}
$repo=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
if(!$OutputDirectory){$OutputDirectory='.codex-run/ephemeral-routing/'+[DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss-fff')}
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
$registryPath=Join-Path $repo 'verification/tla/ephemeral-coverage/qualification-suites.json'
$registry=Get-EphemeralSuiteRegistry $registryPath
$workflowPath=Join-Path $repo '.github/workflows/ephemeral-protocols.yml'
$workflow=[IO.File]::ReadAllText($workflowPath)
$start=[IO.File]::ReadAllText((Join-Path $repo '.github/workflows/start-idempotency.yml'))
$roots=@('src/OrcaCore.Engine.Ephemeral','src/OrcaCore.Core','src/OrcaCore.Abstractions',
    'tests/OrcaCore.Engine.Ephemeral.Tests','tests/OrcaCore.Core.Tests','tests/OrcaCore.DeveloperSurface.Guards',
    'tests/OrcaCore.TestSupport','scripts/verification',
    'verification/tla/ephemeral-coverage','docs/implementation/tla-verification-coverage-plan-2026-11-27.md')
$roots += @('quality-and-verification','workflow-authoring','workflow-contracts','structured-fiber-execution',
    'runtime-resource-governance','event-routing-and-waits','management-and-querying',
    'ephemeral-continuation-ownership','developer-facing-surface','wait-ownership-model-verification') | ForEach-Object { 'openspec/specs/'+$_ }
$roots += @('add-ephemeral-host-shutdown','add-ephemeral-terminal-retention','clarify-ephemeral-start-shutdown',
    'expose-ephemeral-failures-and-settlement','repair-ephemeral-continuation-commit-boundaries',
    'repair-runtime-correctness','recover-latest-governance-state','reshape-developer-facing-interfaces',
    'archive/2026-11-23-verify-ephemeral-wait-ownership-with-tla') | ForEach-Object { 'openspec/changes/'+$_ }
$roots += @('03-domain-model-and-glossary.md','04-requirements-core-runtime.md','05-requirements-events-waits-timers.md',
    '08-requirements-composition.md','09-requirements-management-operations.md','11-non-functional-requirements.md',
    '12-acceptance-criteria.md','17-public-authoring-contract.cs','17-selected-mode-capability-matrix.md','18-semantic-appendix.md') | ForEach-Object { 'docs/specs/'+$_ }
$roots += @($registry.suites | Where-Object workflow -CEQ 'ephemeral-protocols' | ForEach-Object modelDirectory)
$files=@(& git -C $repo ls-files --cached --others --exclude-standard -- @roots)
if($LASTEXITCODE){throw 'Cannot enumerate actual qualification inputs.'}
$files=@($files + @('.github/workflows/ephemeral-protocols.yml','.github/workflows/start-idempotency.yml',
    '.github/workflows/wait-ownership.yml','verification/tla/toolchain.json','Directory.Build.props',
    'tests/OrcaCore.ProviderCertification/TransitionTableTests.cs',
    'verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py',
    'verification/tla/durable-coverage/probes/D07/core-name-successor.json','docs/normative-source-map.md','docs/prerelease-notes.md','.github/workflows/ci.yml',
    'verification/tla/README.md','Directory.Packages.props','global.json','.editorconfig','OrcaCore.slnx') | Sort-Object -Unique)
Assert-EphemeralEventCoverage $workflow $files
Assert-EphemeralEventCoverage $start @('verification/tla/ephemeral-coverage/qualification-suites.json')
foreach($suite in $registry.suites) {
    $null=@(Get-EphemeralReviewedProfiles $suite (Join-Path $repo ($suite.modelDirectory+'/profiles.json')))
    if($suite.workflow -ceq 'start-idempotency') {
        $inputs=@(& git -C $repo ls-files --cached --others --exclude-standard -- $suite.modelDirectory)
        Assert-EphemeralEventCoverage $start $inputs
        if(!$start.Contains("-Case $($suite.id) -OutputDirectory",[StringComparison]::Ordinal)){throw "Start suite '$($suite.id)' is not wired."}
    }
}
$matrix=[regex]::Match($workflow,'(?m)^        case: \[([^\]]+)\]$')
if(!$matrix.Success){throw 'Missing explicit case matrix.'}
$matrixIds=@($matrix.Groups[1].Value.Split(',') | ForEach-Object { $_.Trim() })
$expectedIds=@($registry.suites | Where-Object workflow -CEQ 'ephemeral-protocols' | ForEach-Object id)
$actualSet=[Collections.Generic.HashSet[string]]::new([string[]]$matrixIds,[StringComparer]::Ordinal)
if($actualSet.Count -ne $matrixIds.Count -or !$actualSet.SetEquals([string[]]$expectedIds)){throw 'Matrix must include all seven reviewed cases exactly once.'}
Assert-EphemeralMatrixCommand $workflow
function Assert-CancellationControlCommand([string]$Text) {
    $command='        run: python verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py --output .codex-run/ephemeral-runtime/cancellation-controls'
    if(@($Text.Split([char]10) | Where-Object { $_.TrimEnd([char]13) -ceq $command }).Count -ne 1 -or
       !$Text.Contains('            .codex-run/ephemeral-runtime/**/*.patch',[StringComparison]::Ordinal)) {
        throw [IO.InvalidDataException]::new('[Routing.CancellationControl] Missing exact four-control invocation or raw patch artifact.')
    }
}
Assert-CancellationControlCommand $workflow
if($workflow -cnotmatch '(?m)^      fail-fast: false$'){throw 'Model siblings must retain evidence after a failure.'}
if($workflow -cnotmatch '(?m)^    needs: \[model, runtime\]$' -or
   !$workflow.Contains("MODEL_RESULT -cne 'success'",[StringComparison]::Ordinal) -or
   !$workflow.Contains("RUNTIME_RESULT -cne 'success'",[StringComparison]::Ordinal)){throw 'Missing aggregate success gate.'}
if([regex]::Matches($workflow,'(?m)^\s+if:').Count -ne 3 -or
   $workflow -cnotmatch '(?ms)^  complete:\s*\n(?:(?!^  \S).)*?^    if: always\(\)$') {
    throw 'Only the two artifact steps and unconditional aggregate gate may have conditions.'
}
if([regex]::Matches($workflow,'(?ms)if: always\(\)\s+uses: actions/upload-artifact@v4').Count -ne 2 -or
   [regex]::Matches($workflow,'include-hidden-files: true').Count -ne 2){throw 'Both jobs must retain hidden evidence on failure.'}
$negative=@()
$ownershipInput = 'verification/tla/ephemeral-coverage/ownership-name-successor.json'
if ($files -cnotcontains $ownershipInput) { throw 'Missing reviewed ownership test-name projection.' }
foreach ($eventIndex in @(0,1)) {
    # Either maintained glob routes the new projection. Remove both from just one event.
    $bad = $workflow
    foreach ($glob in @('verification/tla/ephemeral-*/**','verification/tla/ephemeral-coverage/**')) {
        $needle = "      - '$glob'" + ([char]10)
        $occurrences = [regex]::Matches($bad, [regex]::Escape($needle))
        if ($occurrences.Count -ne 2) { throw 'Both events must bind the complete ephemeral evidence directory.' }
        $bad = $bad.Remove($occurrences[$eventIndex].Index, $needle.Length)
    }
    try { Assert-EphemeralEventCoverage $bad @($ownershipInput); throw 'Missing ownership projection trigger accepted.' }
    catch [IO.InvalidDataException] {
        if (!$_.Exception.Message.StartsWith('[Routing.Uncovered]', [StringComparison]::Ordinal)) { throw }
        $negative += @{ name=('MissingOwnershipProjection-'+@('pull_request','push')[$eventIndex]); rejected=$true; message=$_.Exception.Message }
    }
}
foreach($eventIndex in @(0,1)) {
    $needle="      - 'src/OrcaCore.Core/**'"
    $occurrences=[regex]::Matches($workflow,[regex]::Escape($needle))
    if($occurrences.Count -ne 2){throw 'Both maintained events must bind the Core subtree.'}
    $hit=$occurrences[$eventIndex]
    $badGlob=$workflow.Remove($hit.Index,$hit.Length).Insert($hit.Index,"      - 'src/OrcaCore.Core/*'")
    try { Assert-EphemeralEventCoverage $badGlob $files; throw 'A single-star narrowing was accepted.' }
    catch [IO.InvalidDataException] {
        if(!$_.Exception.Message.StartsWith('[Routing.Uncovered]',[StringComparison]::Ordinal)){throw}
        $negative += @{ name=('NarrowedCoreSubtree-'+@('pull_request','push')[$eventIndex]); rejected=$true; message=$_.Exception.Message }
    }
}
foreach($eventIndex in @(0,1)) {
    $needle="      - 'verification/tla/durable-coverage/probes/D07/core-name-successor.json'"+([char]10)
    $first=$workflow.IndexOf($needle,[StringComparison]::Ordinal)
    $second=$workflow.IndexOf($needle,$first+$needle.Length,[StringComparison]::Ordinal)
    if($first -lt 0 -or $second -lt 0){throw 'Both events must bind the current Core name authority'}
    $bad=$workflow.Remove(@($first,$second)[$eventIndex],$needle.Length)
    try { Assert-EphemeralEventCoverage $bad $files; throw 'Missing Core name successor trigger accepted' }
    catch [IO.InvalidDataException] {
        if(!$_.Exception.Message.StartsWith('[Routing.Uncovered]',[StringComparison]::Ordinal)){throw}
        $negative += @{name=('MissingCoreSuccessor-'+@('pull_request','push')[$eventIndex]);rejected=$true;message=$_.Exception.Message}
    }
}
foreach($eventIndex in @(0,1)) {
    $needle="      - 'verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py'"+([char]10)
    $first=$workflow.IndexOf($needle,[StringComparison]::Ordinal)
    $second=$workflow.IndexOf($needle,$first+$needle.Length,[StringComparison]::Ordinal)
    if($first -lt 0 -or $second -lt 0){throw 'Both events must bind the cancellation control runner'}
    $bad=$workflow.Remove(@($first,$second)[$eventIndex],$needle.Length)
    try { Assert-EphemeralEventCoverage $bad $files; throw 'Missing cancellation control trigger accepted' }
    catch [IO.InvalidDataException] {
        if(!$_.Exception.Message.StartsWith('[Routing.Uncovered]',[StringComparison]::Ordinal)){throw}
        $negative += @{name=('MissingCancellationRunner-'+@('pull_request','push')[$eventIndex]);rejected=$true;message=$_.Exception.Message}
    }
}
$bad=$workflow.Replace('        run: python verification/tla/durable-coverage/probes/D07/RunCancellationAuthorityControls.py --output .codex-run/ephemeral-runtime/cancellation-controls','        run: Write-Host skipped')
try { Assert-CancellationControlCommand $bad; throw 'Missing cancellation controls accepted' }
catch [IO.InvalidDataException] {
    if(!$_.Exception.Message.StartsWith('[Routing.CancellationControl]',[StringComparison]::Ordinal)){throw}
    $negative += @{name='MissingCancellationControlInvocation';rejected=$true;message=$_.Exception.Message}
}
$caseExpression='$'+'{{ matrix.case }}'
$commandLine="        run: ./scripts/verification/Invoke-EphemeralProtocolQualification.ps1 -Case '"+$caseExpression+"' -OutputDirectory .codex-run/ephemeral-protocol"
$hardcoded=$workflow.Replace($commandLine,$commandLine.Replace($caseExpression,'E01'))
try { Assert-EphemeralMatrixCommand $hardcoded; throw 'Hardcoded repeated E01 was accepted.' }
catch [IO.InvalidDataException] {
    if(!$_.Exception.Message.StartsWith('[Routing.CommandBinding]',[StringComparison]::Ordinal)){throw}
    $negative += @{ name='HardcodedRepeatedMatrixCase'; rejected=$true; message=$_.Exception.Message }
}
$solutionLine="      - 'OrcaCore.slnx'"+([char]10)
$badWorkflow=[regex]::new([regex]::Escape($solutionLine)).Replace($workflow,'',1)
try { Assert-EphemeralEventCoverage $badWorkflow $files; throw 'A missing PR solution trigger was accepted.' }
catch [IO.InvalidDataException] {
    if(!$_.Exception.Message.StartsWith('[Routing.Uncovered]',[StringComparison]::Ordinal)){throw}
    $negative += @{ name='MissingPullRequestSolutionTrigger'; rejected=$true; message=$_.Exception.Message }
}
$registryLine="      - 'verification/tla/ephemeral-coverage/qualification-suites.json'"+([char]10)
$first=$start.IndexOf($registryLine,[StringComparison]::Ordinal)
$second=$start.IndexOf($registryLine,$first+$registryLine.Length,[StringComparison]::Ordinal)
if($first -lt 0 -or $second -lt 0){throw 'Both legacy events must explicitly bind the registry.'}
$badStart=$start.Remove($second,$registryLine.Length)
try { Assert-EphemeralEventCoverage $badStart @('verification/tla/ephemeral-coverage/qualification-suites.json'); throw 'A missing push registry trigger was accepted.' }
catch [IO.InvalidDataException] {
    if(!$_.Exception.Message.StartsWith('[Routing.Uncovered]',[StringComparison]::Ordinal)){throw}
    $negative += @{ name='MissingPushRegistryTrigger'; rejected=$true; message=$_.Exception.Message }
}
$record=[ordered]@{ status='passed'; sourceRevision=(& git -C $repo rev-parse HEAD); checkedInputPaths=$files;
    matrix=$matrixIds; registrySha256=(Get-LfSha256 $registryPath);
    workflows=@{ ephemeral=(Get-LfSha256 $workflowPath); start=(Get-LfSha256 (Join-Path $repo '.github/workflows/start-idempotency.yml')) };
    events=@{ pull_request=@(Get-EphemeralTriggerPaths $workflow 'pull_request'); push=@(Get-EphemeralTriggerPaths $workflow 'push') };
    negativeControls=$negative }
$record | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $output 'routing-results.json') -Encoding utf8
Write-Host "Both event filters cover $($files.Count) actual/required input paths; $($negative.Count) routing controls rejected."
