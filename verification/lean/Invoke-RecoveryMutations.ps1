#requires -Version 7.3
[CmdletBinding()]
param([Parameter(Mandatory)][string]$ScratchRoot)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$lean = (Resolve-Path "$PSScriptRoot/.lake/build/bin/dagcheck$(if ($IsWindows) { '.exe' })").Path
$base = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot)
$root = Join-Path $base ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root -Force | Out-Null
Write-Host "Evidence $root"
$provider = 'OrcaCore.Providers.InMemory/InMemoryWorkflowProvider.cs'
$timers = 'OrcaCore.Provider.Abstractions/IFencedTimerScheduler.cs'
$driver = 'OrcaCore.Engine.Durable/Driver/DurablePolicyWinnerSelector.cs'
$results = [ordered]@{}
function New-MutantItemGroup([string]$Dir, [string]$Target, [string]$Source, [string]$Before, [string]$After) {
    $project, $file = $Source.Split('/',2)
    $original = (Get-Content -Raw -LiteralPath "$repo/src/$Source").Replace("`r`n", "`n")
    if ([regex]::Matches($original, [regex]::Escape($Before)).Count -ne 1) {
        throw "Mutation site drifted in $Source for '$Before'"
    }
    $original.Replace($Before, $After) | Set-Content -NoNewline "$Dir/$Target"
    @"
  <ItemGroup Condition="'`$(MSBuildProjectName)' == '$project'">
    <Compile Remove="$file" />
    <Compile Include="`$(MSBuildThisFileDirectory)$Target" />
  </ItemGroup>
"@
}

function Invoke-Probe([string]$Name, [string]$Source, [string]$Before, [string]$After, [string]$Expected) {
    $dir = Join-Path $root $Name
    New-Item -ItemType Directory -Path $dir | Out-Null
    $policy = $Source -eq $driver
    $pilot = if ($policy) { 'PolicyProperties' } else { 'AppendProperties' }
    $assembly = if ($policy) { 'OrcaCore.Engine.Durable.Tests' } else { $pilot }
    $options = @()
    if ($Before) {
        $items = New-MutantItemGroup $dir 'Mutant.cs' $Source $Before $After
        if ($Name -eq 'deadline') {
            # Both the selector and the append fence reject a result at equality.
            # Change only that comparison at each site to reach the Lean oracle.
            $items += New-MutantItemGroup $dir 'CommitMutant.cs' 'OrcaCore.Provider.Abstractions/InstanceAuthority.cs' `
                'issued.Deadline <= Floor' 'issued.Deadline < Floor'
        }
        "<Project>$items</Project>" | Set-Content "$dir/mutation.targets"
        $options += "-p:CustomAfterMicrosoftCommonTargets=$dir/mutation.targets"
    }
    dotnet build "$repo/verification/engines/$pilot" -c Release --artifacts-path "$dir/a" @options *> "$dir/build.log"
    if ($LASTEXITCODE) { return 'compile-error' }
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.ArgumentList.Add("$dir/a/bin/$pilot/release/$assembly.dll")
    if ($policy) { $info.ArgumentList.Add($lean) } else { $info.ArgumentList.Add('--differential') }
    $proc = [Diagnostics.Process]::Start($info)
    $out = $proc.StandardOutput.ReadToEndAsync()
    $err = $proc.StandardError.ReadToEndAsync()
    $timeout = !$proc.WaitForExit(60000)
    if ($timeout) { $proc.Kill($true); $proc.WaitForExit() }
    $log = $out.Result + $err.Result
    $log | Set-Content "$dir/check.log"
    $code = $proc.ExitCode
    $proc.Dispose()
    if ($timeout) { return 'timeout' }
    if ($code -eq 0 -and $log -match 'Ok, passed [1-9]') {
        if ($Before) { return 'survived' }
        return 'baseline'
    }
    if ($Before -and $code -eq 1 -and $log -cmatch $Expected) { return 'killed' }
    return 'unexpected-failure'
}

function Test-Guard([string]$Name, [string]$Source, [string]$Before, [string]$After, [string]$Expected) {
    $status = Invoke-Probe $Name $Source $Before $After $Expected
    $results[$Name] = $status
    $results | ConvertTo-Json | Set-Content "$root/results.json"
    Write-Host "$Name $status"
    if (!$Before -and $status -ne 'baseline') { throw "Baseline failed for $Name" }
}

Test-Guard provider $provider
Test-Guard policy $driver
Test-Guard stale $provider 'actualVersion != batch.ExpectedVersion' 'actualVersion.Value < batch.ExpectedVersion.Value' 'Append at 1 expected conflict=True'
Test-Guard orphan $provider 'foreach (var record in batch.OutboxRecords)' 'foreach (var record in batch.OutboxRecords.Take(0))' 'Unexpected prefix accepted 2 2 02 Applied'
# Only ReleaseAsync substitutes the recorded attempt. Keep the positive
# attempt, claimed state and live provider lease checks in CurrentClaim.
$guard = 'CurrentClaim(outboxRecordId, dispatchAttempt) is { } record)'
$release = "$guard`n            {`n                outbox[outboxRecordId] = record with`n                {`n                    State = OutboxRecordState.Retryable,"
$stale = 'dispatchAttempt > 0 && outbox.TryGetValue(outboxRecordId, out var stored) && CurrentClaim(outboxRecordId, stored.Write.DispatchAttempt) is { } record)'
Test-Guard release $provider $release ($release.Replace($guard, $stale)) 'Stale release'
Test-Guard expiry 'OrcaCore.Provider.Abstractions/OutboxStoreRules.cs' 'claimedUntil <= claimedAt' 'claimedUntil < claimedAt' 'expected attempt=2'
Test-Guard timer $timers 'timer.Request.FireAt <= now' 'timer.Request.FireAt < now' 'Timer at .* expected=True'
Test-Guard deadline $driver 'now >= deadline' 'now > deadline' 'Ticks = 0, Failure = False, Limit = 1, Cancel = False \}: deadline outcome mismatch 1,1,0 vs 0,1,1'
if (@($results.Values | Where-Object { $_ -eq 'killed' }).Count -ne 6) {
    throw 'Expected six specific semantic failures. Inspect results.json and the individual logs.'
}
exit 0
