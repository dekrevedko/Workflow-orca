param(
 [Parameter(Mandatory)][ValidateSet('PostgreSQL','SQLServer')][string]$Provider,
 [Parameter(Mandatory)][ValidateSet('BeforeMatchApply','AfterMatchApplyBeforeReply')][string]$Cut,
 [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$repo=(Resolve-Path (Join-Path $PSScriptRoot '../../../../..')).Path
Import-Module (Join-Path $repo 'scripts/verification/EphemeralQualification.psm1') -Force
$source=Assert-EphemeralRepositoryClean $repo
$output=New-EphemeralEvidenceDirectory ([IO.Path]::GetFullPath($OutputDirectory,$repo))
if([string]::IsNullOrWhiteSpace($env:ORCACORE_D02_CONNECTION)){throw 'Set ORCACORE_D02_CONNECTION for disposable database; never retained.'}
$schema='d02_'+[IO.Path]::GetFileName($output).Replace('-','_').ToLowerInvariant()
if($schema -cnotmatch '^[a-z0-9_]{1,63}$'){throw 'Invalid fresh schema'}
$scratch=Join-Path $repo ('.codex-run/d02-cold-'+[guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Program.cs.txt') -Destination (Join-Path $scratch 'Program.cs')
$xml='<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Exe</OutputType><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup><PackageReference Include="Microsoft.Extensions.DependencyInjection" />'
foreach($path in @('tests/OrcaCore.ProviderCertification/OrcaCore.ProviderCertification.csproj','src/OrcaCore.Providers.PostgreSql/OrcaCore.Providers.PostgreSql.csproj','src/OrcaCore.Providers.SqlServer/OrcaCore.Providers.SqlServer.csproj')){
 $xml+='<ProjectReference Include="'+[Security.SecurityElement]::Escape((Join-Path $repo $path))+'" />'
}
$xml+='</ItemGroup></Project>'
$project=Join-Path $scratch 'Worker.csproj';[IO.File]::WriteAllText($project,$xml,[Text.UTF8Encoding]::new($false))
$code=Invoke-EphemeralNative 'dotnet' @('build',$project,'-c','Release','-warnaserror','--nologo') $repo (Join-Path $output 'build.log') 1200
if($code -ne 0){throw 'Cold worker build failed'}
$worker=Join-Path $scratch 'bin/Release/net10.0/Worker.dll'
$native=@([ordered]@{stage='build';exitCode=$code});$rows=@()
foreach($stage in @('initialize','seed','fault','recover')){
 $code=Invoke-EphemeralNative 'dotnet' @($worker,$stage,$Provider,$Cut,$output,$schema) $repo (Join-Path $output "$stage.log") 180
 $native+=[ordered]@{stage=$stage;exitCode=$code}
 $native|ConvertTo-Json -Depth 5|Set-Content (Join-Path $output 'native.json') -Encoding utf8NoBOM
 if($code -ne 0){throw "Cold stage failed: $stage"}
 if($stage -cne 'initialize'){$rows+=Get-Content (Join-Path $output "$stage.json") -Raw|ConvertFrom-Json}
}
$stages=@('seed','fault','recover');$hash=(Get-FileHash $worker).Hash.ToLowerInvariant()
for($i=0;$i -lt 3;$i++){
 $r=$rows[$i]
 if($r.provider -cne $Provider -or $r.schema -cne $schema -or $r.workerSha256 -cne $hash -or $r.report.stage -cne $stages[$i] -or $r.report.cut -cne $Cut -or !$r.report.success){throw 'Cold identity mismatch'}
 if($r.report.consumed -ne [int]($i -eq 2) -or $r.report.completed -ne [int]($i -eq 2)){throw 'Cold consumption/completion boundary mismatch'}
 $applied=($i -eq 2 -or ($i -eq 1 -and $Cut -ceq 'AfterMatchApplyBeforeReply'))
 if($r.report.matches -ne [int]$applied -or $r.report.inboxState -cne $(if($applied){'Applied'}else{'Received'})){throw 'Cold match boundary mismatch'}
}
if(@($rows.report.processId|Sort-Object -Unique).Count -ne 3){throw 'Need three distinct actual application processes'}
foreach($field in @('instanceId','waitId','eventId')){
 if(@($rows|ForEach-Object{$_.report.$field}|Sort-Object -Unique).Count -ne 1){throw "Cold record identity differs: $field"}
}
foreach($field in @('providerAssembly','providerSha256','providerVersion')){
 if(@($rows|ForEach-Object{$_.$field}|Sort-Object -Unique).Count -ne 1){throw 'Loaded provider differs'}
}
$final=$rows[2].report
if([string]::IsNullOrWhiteSpace($final.winningId) -or $final.winningState -cne 'Dispatched' -or $final.active -ne 0 -or $final.pending -ne 0){throw 'Exact recovered handoff missing'}
if(($Cut -ceq 'BeforeMatchApply') -eq ($final.winningId -ceq $final.candidateId)){throw 'Winning versus discarded physical continuation identity differs'}
if((Assert-EphemeralRepositoryClean $repo) -cne $source){throw 'Source changed'}
[ordered]@{status='passed';sourceRevision=$source;sourceTree=(& git -C $repo rev-parse 'HEAD^{tree}').Trim();provider=$Provider;cut=$Cut;schema=$schema;native=$native;rows=$rows;workerSha256=$hash;probeSha256=(Get-FileHash (Join-Path $PSScriptRoot 'Program.cs.txt')).Hash.ToLowerInvariant();scope='Simulated before-apply/lost-reply exception, followed by genuine clean application process replacement. Fresh inbox pump discovers Received without broker replay. Not abrupt OS kill or database server restart.'}|ConvertTo-Json -Depth 12|Set-Content (Join-Path $output 'qualification.json') -Encoding utf8NoBOM
Write-Output "$Provider $Cut qualified three distinct worker processes."
