[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$ToolDirectory = (Join-Path $PSScriptRoot '../../.codex-run/lean-mutation-tools')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$output = [IO.Path]::GetFullPath($OutputDirectory)
$tools = [IO.Path]::GetFullPath($ToolDirectory)
$version = '5.2.0'
if (Test-Path "$output/reports/mutation-report.json") { throw 'Choose a fresh evidence directory.' }
New-Item -ItemType Directory -Force -Path $tools | Out-Null
$existing = dotnet tool list --tool-path $tools
if ($LASTEXITCODE) { throw 'Could not inspect mutation tools.' }
if (!($existing -match '^dotnet-stryker\s+')) {
    dotnet tool install dotnet-stryker --version $version --tool-path $tools
    if ($LASTEXITCODE) { throw 'Stryker installation failed.' }
} elseif (!($existing -match ('^dotnet-stryker\s+' + [regex]::Escape($version) + '\s'))) {
    throw "Expected Stryker $version in $tools."
}

# Stryker uses character offsets. Derive them from the checked-out text so LF and
# CRLF files target the same dependency and cycle checks.
$source = "$root/src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunValidation.cs"
$text = [IO.File]::ReadAllText($source)
$start = $text.IndexOf('var dependencies = node.DirectDependencies;', [StringComparison]::Ordinal)
$end = $text.IndexOf('return Array.AsReadOnly(nodes);', [StringComparison]::Ordinal)
if ($start -lt 0 -or $end -le $start) { throw 'Graph validation span no longer resolves.' }
Push-Location "$PSScriptRoot/MutationTests"
try {
    & "$tools/dotnet-stryker" --project OrcaCore.Runtime.Protocol.csproj `
        --mutate "**/DagRunValidation.cs{$start..$end}" --configuration Release --concurrency 3 `
        --reporter Json --skip-version-check --output $output
    if ($LASTEXITCODE) { throw "Stryker failed with exit $LASTEXITCODE." }
} finally { Pop-Location }

$report = Get-Content -Raw -LiteralPath "$output/reports/mutation-report.json" | ConvertFrom-Json
$files = @($report.files.psobject.Properties | Where-Object { $_.Name -match '[/\\]DagRunValidation\.cs$' })
if ($files.Count -ne 1) { throw 'Missing or ambiguous production graph target.' }
$first = 1 + ([regex]::Matches($text.Substring(0, $start), "\n")).Count
$last = 1 + ([regex]::Matches($text.Substring(0, $end), "\n")).Count
$mutants = @($files[0].Value.mutants | Where-Object {
    $_.location.start.line -ge $first -and $_.location.start.line -lt $last -and $_.status -ne 'Ignored'
})
$misses = @($mutants | Where-Object { $_.status -ne 'Killed' -or $_.killedBy.Count -eq 0 })
$mutants | Group-Object status | Select-Object Name, Count | Format-Table
if ($mutants.Count -lt 20 -or $misses.Count) {
    $misses | Select-Object id, status, replacement | Format-Table -Wrap
    throw "Expected at least 20 targeted mutants and a test killing each one. See $output/reports/mutation-report.json"
}
Write-Host "Graph mutations killed by tests: $($mutants.Count)/$($mutants.Count)."
