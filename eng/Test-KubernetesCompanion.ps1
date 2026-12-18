param(
    [Parameter(Mandatory)]
    [ValidatePattern('\A(?:1\.0\.0|\d+\.\d+\.\d+-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)\z')]
    [string] $Version,
    [Parameter(Mandatory)]
    [ValidateNotNullOrEmpty()]
    [string] $Context,
    [string] $PackageDirectory = 'artifacts/packages'
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($env:ORCA_COMPANION_POSTGRES)) {
    throw 'Set ORCA_COMPANION_POSTGRES to the connection string of a disposable PostgreSQL database.'
}

$repo = Split-Path $PSScriptRoot -Parent
$feed = [IO.Path]::GetFullPath($PackageDirectory, $repo)
$referenceVersion = if ($Version -ceq '1.0.0') { "[$Version]" } else { $Version }
$fixture = Join-Path $repo 'samples/OrcaCore.KubernetesCompanion'
$consumer = Join-Path ([IO.Path]::GetTempPath()) "orcacore-companion-$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $consumer | Out-Null
Copy-Item -LiteralPath (Join-Path $fixture 'Program.cs'), (Join-Path $fixture 'ClusterJobs.cs') -Destination $consumer

@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="OrcaCore" Version="$referenceVersion" />
    <PackageReference Include="OrcaCore.Durable.Hosting" Version="$referenceVersion" />
    <PackageReference Include="OrcaCore.Providers.PostgreSql" Version="$referenceVersion" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $consumer 'Consumer.csproj') -Encoding utf8NoBOM

$config = [xml]@'
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="candidate"><package pattern="OrcaCore" /><package pattern="OrcaCore.*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
'@
$config.configuration.packageSources.add[0].SetAttribute('value', $feed)
$config.Save((Join-Path $consumer 'NuGet.Config'))

Push-Location $consumer
try {
    & dotnet restore Consumer.csproj --configfile NuGet.Config --packages packages --no-http-cache --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Native companion package restore failed.' }
    $packageVersion = $Version.ToLowerInvariant()
    foreach ($package in Get-ChildItem -Directory 'packages' -Filter 'orcacore*') {
        $cached = Join-Path $package.FullName "$packageVersion/$($package.Name).$packageVersion.nupkg"
        $source = Join-Path $feed "$($package.Name).$packageVersion.nupkg"
        # Linux feeds preserve the canonical package-id casing.
        $original = @(Get-ChildItem -LiteralPath $feed -File -Filter '*.nupkg' | Where-Object Name -IEQ ([IO.Path]::GetFileName($source)))
        if ($original.Count -ne 1 -or (Get-FileHash -LiteralPath $cached).Hash -cne (Get-FileHash -LiteralPath $original[0].FullName).Hash) {
            throw "Candidate package byte mismatch for $($package.Name)."
        }
    }
    & dotnet build Consumer.csproj -c Release --no-restore --nologo -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Native companion build failed.' }

    $saved = @{}
    foreach ($name in 'ORCA_COMPANION_CONTEXT', 'ORCA_COMPANION_NAMESPACE', 'ORCA_COMPANION_SCHEMA', 'ORCA_COMPANION_CASE') {
        $saved[$name] = [Environment]::GetEnvironmentVariable($name)
    }
    try {
        $env:ORCA_COMPANION_CONTEXT = $Context
        foreach ($scenario in 'stale', 'nonterminal') {
            $id = [Guid]::NewGuid().ToString('N')
            $namespace = "orca-companion-$id"
            $schema = "orca_companion_$id"
            $created = & kubectl --context $Context --request-timeout=15s create namespace $namespace -o json
            if ($LASTEXITCODE -ne 0) { throw "Could not create qualification namespace $namespace." }
            $identity = ($created | ConvertFrom-Json).metadata
            if ($identity.name -cne $namespace -or [string]::IsNullOrWhiteSpace($identity.uid)) {
                throw "Could not identify the created qualification namespace $namespace."
            }
            try {
                $env:ORCA_COMPANION_NAMESPACE = $namespace
                $env:ORCA_COMPANION_SCHEMA = $schema
                $env:ORCA_COMPANION_CASE = $scenario
                $output = & dotnet bin/Release/net10.0/Consumer.dll
                $exitCode = $LASTEXITCODE
                $output | Write-Output
                if ($exitCode -ne 0 -or -not ($output -like "Kubernetes companion verified ${scenario}:*")) {
                    throw "Native companion case '$scenario' did not finish."
                }
            }
            finally {
                $delete = @{ apiVersion = 'v1'; kind = 'DeleteOptions'; preconditions = @{ uid = $identity.uid } }
                $delete | ConvertTo-Json -Compress |
                    & kubectl --context $Context --request-timeout=30s delete --raw "/api/v1/namespaces/$namespace" -f - |
                    Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning "Could not clean up $namespace with its original UID." }
            }
        }
    }
    finally {
        foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
    }
}
finally { Pop-Location }

Write-Output "Native companion cases passed from $consumer."
