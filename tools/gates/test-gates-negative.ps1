param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab',
    [string]$Publish = '',
    [string]$GateExe = '',
    [string]$NuGetConfig = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Publish)) { $Publish = Join-Path $LabRoot 'review-r1\publish\host' }
if (-not (Test-Path $Publish)) { throw "Publish directory not found: $Publish" }
$dotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft/dotnet/dotnet.exe'
if (-not (Test-Path $dotnet)) { throw "dotnet not found: $dotnet" }
if ([string]::IsNullOrWhiteSpace($GateExe)) {
    $found = Get-ChildItem (Join-Path $LabRoot 'artifacts') -Filter 'HIS.Portal.Gates.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $GateExe = $found.FullName }
}
if ([string]::IsNullOrWhiteSpace($GateExe) -or -not (Test-Path $GateExe)) {
    throw "Gate executable not found; build tools/HIS.Portal.Gates first."
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sampleRoot = Join-Path $LabRoot "gate-negative\$stamp-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Path $sampleRoot -Force | Out-Null
$results = @()

function Assert-Rejected([string]$name, [int]$exitCode, [string]$output, [string]$expectedToken) {
    if ($exitCode -eq 0) {
        throw "$name unexpectedly accepted its negative sample."
    }
    if (-not [string]::IsNullOrWhiteSpace($expectedToken) -and -not $output.Contains($expectedToken)) {
        throw "$name rejected the sample but did not report '$expectedToken'."
    }
    $script:results += [pscustomobject]@{ Gate = $name; ExitCode = $exitCode; Token = $expectedToken }
    Write-Host ("{0}: rejected (exit={1}, token={2})" -f $name, $exitCode, $expectedToken) -ForegroundColor Green
}

# G1 exact-assets negatives are covered by test-g1-assets.ps1.

# G2/G3: one compiled negative assembly with a business namespace and type.
$negativeProject = Join-Path $sampleRoot 'metadata\Negative.csproj'
$negativeSource = Join-Path $sampleRoot 'metadata\Negative.cs'
New-Item -ItemType Directory -Path (Split-Path $negativeProject) -Force | Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
</Project>
'@ | Set-Content -Encoding utf8 $negativeProject
@'
namespace HIS.Portal.Modules.Negative;

public sealed class VisitRecord
{
}

public interface IVisitRepository
{
}
'@ | Set-Content -Encoding utf8 $negativeSource

if ([string]::IsNullOrWhiteSpace($NuGetConfig)) { $NuGetConfig = Join-Path $Root 'NuGet.config' }
$negativeArtifacts = Join-Path $sampleRoot 'metadata\artifacts'
& $dotnet restore $negativeProject --configfile $NuGetConfig --packages (Join-Path $LabRoot 'packages') -p:ArtifactsPath=$negativeArtifacts --disable-parallel --no-http-cache | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Negative metadata sample restore failed.' }
& $dotnet build $negativeProject -c Release --no-restore -p:ArtifactsPath=$negativeArtifacts -m:1 --disable-build-servers | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Negative metadata sample build failed.' }
$negativeDll = Get-ChildItem $negativeArtifacts -Filter 'Negative.dll' -Recurse | Select-Object -First 1
if (-not $negativeDll) { throw 'Negative metadata sample DLL not found.' }
foreach ($assembly in @('HIS.Portal.Host.dll','HIS.Portal.SDK.dll','HIS.Portal.SDK.Packaging.dll','HIS.Portal.UI.Avalonia.dll','HIS.Portal.State.dll','HIS.Portal.Packaging.dll','HIS.Portal.Updater.dll','HIS.Portal.Runtime.dll')) {
    Copy-Item (Join-Path $Publish $assembly) (Join-Path $negativeDll.DirectoryName $assembly) -Force
}

$g2Out = & $GateExe G2 --root $sampleRoot --assemblies $negativeDll.DirectoryName 2>&1 | Out-String
Assert-Rejected 'G2' $LASTEXITCODE $g2Out 'ForbiddenBusinessType'

$g3Out = & $GateExe G3 --root $sampleRoot --assemblies $negativeDll.DirectoryName 2>&1 | Out-String
Assert-Rejected 'G3' $LASTEXITCODE $g3Out 'ForbiddenBusinessType'

# G4: forbidden business string in production source.
$g4 = Join-Path $sampleRoot 'g4'
$g4SourceDir = Join-Path $g4 'src\HIS.Portal.SDK'
New-Item -ItemType Directory -Path $g4SourceDir -Force | Out-Null
@'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
</Project>
'@ | Set-Content -Encoding utf8 (Join-Path $g4SourceDir 'HIS.Portal.SDK.csproj')
@'
internal static class BadBusinessString
{
    internal const string Value = "Oracle";
}
'@ | Set-Content -Encoding utf8 (Join-Path $g4SourceDir 'Bad.cs')
$g4Out = & $GateExe G4 --root $g4 2>&1 | Out-String
Assert-Rejected 'G4' $LASTEXITCODE $g4Out 'ForbiddenBusinessString'

# G5: publish directory containing M1/tests artefacts.
$g5Publish = Join-Path $sampleRoot 'g5\publish'
New-Item -ItemType Directory -Path (Join-Path $g5Publish 'tests') -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $g5Publish 'HIS.Portal.Host.exe') | Out-Null
New-Item -ItemType File -Path (Join-Path $g5Publish 'HIS.Portal.App.dll') | Out-Null
New-Item -ItemType File -Path (Join-Path $g5Publish 'tests\fixture.dll') | Out-Null
$g5Out = & $GateExe G5 --root $sampleRoot --publish $g5Publish 2>&1 | Out-String
Assert-Rejected 'G5' $LASTEXITCODE $g5Out 'ForbiddenPublish'

# DG-1: duplicate ID, missing dependency and wrong count.
$dgRoot = Join-Path $sampleRoot 'dg1'
New-Item -ItemType Directory -Path $dgRoot -Force | Out-Null
@'
### 5.2 任务表

| ID | 切片 | 任务 | 输出 | 依赖 | 验收 | 状态 |
| --- | --- | --- | --- | --- | --- | --- |
| P2-001 | S0 | duplicate | x | — | x | 设计 |
| P2-001 | S0 | duplicate again | x | P2-999 | x | 设计 |

### 5.3 阶段图与任务图校验
'@ | Set-Content -Encoding utf8 (Join-Path $dgRoot 'design.md')
$dgOut = & $GateExe DG-1 --root $dgRoot --design (Join-Path $dgRoot 'design.md') 2>&1 | Out-String
Assert-Rejected 'DG-1' $LASTEXITCODE $dgOut 'DuplicateTaskId'

$results | Format-Table Gate, ExitCode, Token -AutoSize | Out-String | Write-Host
Write-Host "NEGATIVE GATES: PASS (all rejected; samples=$sampleRoot)" -ForegroundColor Green
exit 0
