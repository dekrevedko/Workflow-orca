param(
    [Parameter(Mandatory)][string]$Base,
    [Parameter(Mandatory)][string]$Candidate,
    [string]$IlDasm = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft SDKs/Windows/v10.0A/bin/NETFX 4.8 Tools/x64/ildasm.exe')
)
$ErrorActionPreference = 'Stop'
function Get-ExecutableListingHash([string]$Assembly) {
    $path = (Resolve-Path -LiteralPath $Assembly).Path
    $scratch = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid()))
    Push-Location -LiteralPath $scratch.FullName
    try {
        & $IlDasm /utf8 /out=provider.il /nobar /tokens /bytes /raweh /caverbal $path
        if ($LASTEXITCODE) { throw "ILDasm failed for $path" }
        $il = [IO.File]::ReadAllText((Join-Path $scratch.FullName 'provider.il')).Replace("`r`n","`n")
        if (!$il.Contains('DISASSEMBLY COMPLETE')) { throw 'Incomplete listing' }
        $il = [regex]::Replace($il,'(?m)^// (?:MVID: \{[0-9A-F-]{36}\}|Image base: 0x[0-9A-Fa-f]+)\n','')
        $info = '(?m)(^  \.custom [^\n]*System\.Reflection\.AssemblyInformationalVersionAttribute/[^\n]*\n) += \{string\(''1\.0\.0\+[0-9a-f]{40}''\)\}\n(?:    //[^\n]*\n)+'
        if ([regex]::Matches($il,$info).Count -ne 1) { throw 'Unexpected build version attribute' }
        $il = [regex]::Replace($il,$info,'$1')
        if (!$il.EndsWith("`n")) { throw 'Unexpected output termination' }
        $bytes=[Text.Encoding]::UTF8.GetBytes($il.Substring(0,$il.Length-1))
        $hasher = [Security.Cryptography.SHA256]::Create()
        try { return [BitConverter]::ToString($hasher.ComputeHash($bytes)).Replace('-','').ToLowerInvariant() }
        finally { $hasher.Dispose() }
    }
    finally {
        Pop-Location
        foreach ($item in 'provider.il','provider.res','OrcaCore.Providers.SqlServer.Migrations.001_initial.sql') {
            [IO.File]::Delete((Join-Path $scratch.FullName $item))
        }
        [IO.Directory]::Delete($scratch.FullName)
    }
}
$left=Get-ExecutableListingHash $Base
$right=Get-ExecutableListingHash $Candidate
Write-Output "$left  $Base"
Write-Output "$right  $Candidate"
if ($left -ne $right) { exit 1 }
