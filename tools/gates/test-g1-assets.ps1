param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab',
    [string]$GateExe = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($GateExe)) {
    $found = Get-ChildItem (Join-Path $LabRoot 'artifacts') -Filter 'HIS.Portal.Gates.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $GateExe = $found.FullName }
}
if ([string]::IsNullOrWhiteSpace($GateExe) -or -not (Test-Path $GateExe)) {
    throw "Gate executable not found; build tools/HIS.Portal.Gates first."
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sampleRoot = Join-Path $LabRoot "g1-assets-$stamp-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Path $sampleRoot -Force | Out-Null
$results = @()

function Write-Csproj([string]$path, [string]$projectReference) {
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    $reference = if ([string]::IsNullOrWhiteSpace($projectReference)) {
        ''
    } elseif ($projectReference.TrimStart().StartsWith('<ProjectReference')) {
        "<ItemGroup>$projectReference</ItemGroup>"
    } else {
        "<ItemGroup><ProjectReference Include=`"$projectReference`" /></ItemGroup>"
    }
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
  $reference
</Project>
"@ | Set-Content -Encoding utf8 $path
}

function Write-Assets([string]$path, [string]$projectName, [string]$projectPath, [string[]]$packages = @()) {
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    $libraries = [ordered]@{}
    foreach ($package in $packages) {
        $libraries[$package] = @{ type = 'package'; sha512 = '' }
    }
    $document = [ordered]@{
        version = 3
        targets = @{ 'net10.0' = @{} }
        libraries = $libraries
        project = [ordered]@{
            version = '0.1.0-s0'
            restore = [ordered]@{
                projectName = $projectName
                projectPath = $projectPath
            }
            frameworks = @{ 'net10.0' = @{ framework = 'net10.0' } }
        }
    }
    $document | ConvertTo-Json -Depth 8 | Set-Content -Encoding utf8 $path
}

function Invoke-G1([string]$name, [string]$sample, [string]$project, [string]$expectedToken) {
    $json = Join-Path $sample "G1-$name.json"
    $log = Join-Path $sample "G1-$name.log"
    $arguments = @('G1', '--root', $sample, '--artifacts', (Join-Path $sample 'artifacts'), '--project', $project, '--json', $json)
    & $GateExe @arguments 2>&1 | Tee-Object -FilePath $log
    $code = $LASTEXITCODE
    if ($code -eq 0) { throw "G1 negative '$name' was accepted." }
    if (-not (Select-String -Path $log -Pattern $expectedToken -Quiet)) {
        throw "G1 negative '$name' failed with exit $code but did not report $expectedToken."
    }
    $script:results += [pscustomobject]@{ Case = $name; ExitCode = $code; Token = $expectedToken }
    Write-Host "G1 ${name}: rejected (exit=$code, token=$expectedToken)" -ForegroundColor Green
}

# A. Forbidden project reference, with a matching fake assets file so this tests the reference.
$badRef = Join-Path $sampleRoot 'bad-reference'
$badProject = Join-Path $badRef 'src\HIS.Portal.SDK\HIS.Portal.SDK.csproj'
Write-Csproj $badProject '..\..\HIS.Portal.App\HIS.Portal.App.csproj'
Write-Assets (Join-Path $badRef 'artifacts\obj\HIS.Portal.SDK\project.assets.json') 'HIS.Portal.SDK' $badProject
Invoke-G1 'forbidden-project-reference' $badRef $badProject 'ForbiddenProjectReference'

# B. Duplicate/stale assets for the same project path must not be masked by recursive lookup.
$duplicate = Join-Path $sampleRoot 'duplicate-assets'
$duplicateProject = Join-Path $duplicate 'src\HIS.Portal.SDK\HIS.Portal.SDK.csproj'
Write-Csproj $duplicateProject ''
Write-Assets (Join-Path $duplicate 'artifacts\obj\HIS.Portal.SDK\project.assets.json') 'HIS.Portal.SDK' $duplicateProject
Write-Assets (Join-Path $duplicate 'artifacts\stale\project.assets.json') 'HIS.Portal.SDK' $duplicateProject
Invoke-G1 'duplicate-assets' $duplicate $duplicateProject 'DuplicateAssetsForProject'

# C. A stale same-name assets file from another project path must not stand in for the current one.
$stale = Join-Path $sampleRoot 'stale-assets'
$staleProject = Join-Path $stale 'src\HIS.Portal.SDK\HIS.Portal.SDK.csproj'
Write-Csproj $staleProject ''
Write-Assets (Join-Path $stale 'artifacts\stale\project.assets.json') 'HIS.Portal.SDK' (Join-Path $stale 'src\HIS.Portal.Runtime\HIS.Portal.Runtime.csproj')
Invoke-G1 'stale-project-path' $stale $staleProject 'AssetsMissingForProject'

# D. Transitive forbidden package in the exact assets file.
$transitive = Join-Path $sampleRoot 'transitive-assets'
$transitiveProject = Join-Path $transitive 'src\HIS.Portal.SDK\HIS.Portal.SDK.csproj'
Write-Csproj $transitiveProject ''
Write-Assets (Join-Path $transitive 'artifacts\obj\HIS.Portal.SDK\project.assets.json') 'HIS.Portal.SDK' $transitiveProject @('Oracle.ManagedDataAccess/19.0.0')
Invoke-G1 'transitive-forbidden-package' $transitive $transitiveProject 'ForbiddenTransitivePackage'

# E. Gates build-only edge cannot be used by a non-Host production project.
$gateNonHost = Join-Path $sampleRoot 'gate-edge-non-host'
$gateNonHostProject = Join-Path $gateNonHost 'src\HIS.Portal.SDK\HIS.Portal.SDK.csproj'
Write-Csproj $gateNonHostProject '<ProjectReference Include="..\..\tools\HIS.Portal.Gates\HIS.Portal.Gates.csproj" ReferenceOutputAssembly="false" Private="false" PrivateAssets="all" ExcludeAssets="all" />'
New-Item -ItemType Directory -Path (Join-Path $gateNonHost 'tools\HIS.Portal.Gates') -Force | Out-Null
Write-Assets (Join-Path $gateNonHost 'artifacts\obj\HIS.Portal.SDK\project.assets.json') 'HIS.Portal.SDK' $gateNonHostProject
Invoke-G1 'gate-edge-non-host' $gateNonHost $gateNonHostProject 'GateReferenceOnlyFromHost'

# F. Host -> Gates is rejected unless it carries the exact build-only metadata.
$gateBadMeta = Join-Path $sampleRoot 'gate-edge-bad-metadata'
$gateBadMetaProject = Join-Path $gateBadMeta 'src\HIS.Portal.Host\HIS.Portal.Host.csproj'
Write-Csproj $gateBadMetaProject '<ProjectReference Include="..\..\tools\HIS.Portal.Gates\HIS.Portal.Gates.csproj" />'
New-Item -ItemType Directory -Path (Join-Path $gateBadMeta 'tools\HIS.Portal.Gates') -Force | Out-Null
Write-Assets (Join-Path $gateBadMeta 'artifacts\obj\HIS.Portal.Host\project.assets.json') 'HIS.Portal.Host' $gateBadMetaProject
Invoke-G1 'gate-edge-bad-metadata' $gateBadMeta $gateBadMetaProject 'GateReferenceMetadataInvalid'

$results | Format-Table Case, ExitCode, Token -AutoSize | Out-String | Write-Host
Write-Host "G1 NEGATIVE: PASS (samples=$sampleRoot)" -ForegroundColor Green
exit 0
