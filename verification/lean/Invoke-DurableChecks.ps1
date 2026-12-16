[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
function Test-History([string]$Project, [string]$Failure, [string[]]$Parameters = @()) {
    $base = @('run','-c','Release','--project',"../engines/$Project",'--') + $Parameters
    foreach ($seed in 12345,971) {
        $gamma = if ($seed -eq 971) { 31729 } else { 67891 }
        dotnet @base --replay $seed $gamma
        if ($LASTEXITCODE) { throw "$Project failed for $seed" }
    }
    $lines = & dotnet @base --negative-control 2>&1 | ForEach-Object { $_.ToString() }
    if ($LASTEXITCODE -ne 1 -or !($lines -match "^Label of failing property: .*$Failure") -or
        !($lines -match '^Shrunk:')) {
        $lines | Write-Host
        throw "$Project missed its negative control"
    }
    Write-Host "$Project detected and shrank $Failure"
}

Push-Location $PSScriptRoot
try {
    $lean = if ($IsWindows) { '.lake/build/bin/dagcheck.exe' } else { '.lake/build/bin/dagcheck' }
    Test-History StorageProperties 'wrong group anchor' @($lean)
    Test-History PolicyProperties 'deadline outcome mismatch' @($lean)
    Test-History PageProperties 'checkpoint identity mismatch'
}
finally { Pop-Location }
exit 0
