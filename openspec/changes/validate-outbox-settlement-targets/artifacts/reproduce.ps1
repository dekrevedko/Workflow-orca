param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
$env:DOTNET_PROCESSOR_COUNT = 4
$env:MSBUILDDISABLENODEREUSE = 1
function Assert-ProbeExit {
    if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE)" }
}
if (Test-Path -LiteralPath $Output) { throw 'Choose an unused output directory.' }
$root = (New-Item -ItemType Directory -Path $Output).FullName
$source = (New-Item -ItemType Directory -Path "$root/lab").FullName
$repo = (Resolve-Path "$PSScriptRoot/../../../..").Path
$head = '5aa87e415e259750fd764127ad415091f68cbfff'
git -C $repo archive --format=zip --output="$root/reference.zip" $head -- src tests samples scripts .editorconfig global.json LICENSE README.md Directory.Build.props Directory.Packages.props
Assert-ProbeExit
tar -xf "$root/reference.zip" -C $source
Assert-ProbeExit
Push-Location $source
try {
    $env:OUTBOX_PROBE = $root
    git apply --whitespace=nowarn "$PSScriptRoot/reproduce.patch"
    Assert-ProbeExit
    foreach ($part in 'ProviderCertification','Providers.PostgreSql.Tests','Providers.SqlServer.Tests') {
        dotnet test "tests/OrcaCore.$part" -c Release --filter 'FullyQualifiedName~DeadLetterTests.Publication' -p:NuGetAudit=false
        Assert-ProbeExit
    }
    foreach ($provider in 'InMemory','PostgreSql','SqlServer') {
        $name = if ($provider -eq 'InMemory') { $provider } else { $provider + 'DurableProviderOptions' }
        $actual = Get-Content "$root/$name.tsv"
        if ($actual.Count -ne 29 -or (Compare-Object (Get-Content "$PSScriptRoot/$provider.tsv") $actual -SyncWindow 0 -CaseSensitive)) {
            throw "Unexpected baseline for $provider"
        }
        Write-Output "$provider matched all 28 baseline observations."
    }
} finally {
    Remove-Item Env:OUTBOX_PROBE -ErrorAction SilentlyContinue
    Pop-Location
}
