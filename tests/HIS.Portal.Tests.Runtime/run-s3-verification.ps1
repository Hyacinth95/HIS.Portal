<#
.SYNOPSIS
  Reproducible S3 verification entry point for HIS.Portal (P2-050..P2-053).

.DESCRIPTION
  Builds the two neutral fixture versions (Debug/Release, win-x64), restores/builds the S3 runtime
  test project and runs the S3 tests with a unique lab directory. Optional -Full also builds every
  solution project and runs every test project (State without a RID), plus the S1 package-tool vectors.
  S1 package-tool vectors.

  Design notes:
  * `dotnet build HIS.Portal.slnx -p:RuntimeIdentifier=win-x64` is rejected by the SDK
    (NETSDK1134: solution-level RID builds are unsupported). The full run therefore builds each
    solution project with the RID and runs each test project separately. Test counts are summed.
  * The S2 acceptance test `P2_R1_DefaultTestEntry_ResolvesDriverForCurrentConfiguration` asserts
    that the test output folder is `debug`/`release`; a RID build produces `debug_win-x64`. The
    State test project is therefore built and run WITHOUT a RID, which is also what the S2 evidence
    used. All other test projects use win-x64 RID builds.
  * Nothing is deleted from an existing lab. Every run writes to its own timestamped directory
    unless -LabRoot points at an existing lab (reused intentionally).

.PARAMETER Root
  Repository root. Defaults to the parent folder that contains HIS.Portal.slnx.

.PARAMETER LabRoot
  Lab directory outside the repository. Default: <repo parent>\..\HIS.Portal-S3-Lab\s3-<timestamp>.
  Must stay outside the working tree (the script refuses a lab under Root).

.PARAMETER Configuration
  Debug (default) or Release.

.PARAMETER ArtifactsPath
  Build output directory. Default: <LabRoot>\artifacts.

.PARAMETER FixtureArtifacts
  Pre-built fixture artifacts directory. When omitted the fixtures are built into
  <LabRoot>\fixtures-artifacts.

.PARAMETER Filter
  Optional dotnet test filter, e.g. FullyQualifiedName~P2_050.

.PARAMETER Full
  Build all solution projects and run all test projects (baseline, unit, packaging, state, runtime)
  and the S1 package-tool vectors. The State tests are always run without a RID.

.EXAMPLE
  pwsh -File tests/HIS.Portal.Tests.Runtime/run-s3-verification.ps1 -Configuration Debug

.EXAMPLE
  pwsh -File tests/HIS.Portal.Tests.Runtime/run-s3-verification.ps1 `
    -LabRoot F:\HIS.Portal-S3-Lab\s3-20261111-054033 -Configuration Debug -Filter FullyQualifiedName~P2_051
#>
[CmdletBinding()]
param(
    [string]$Root = '',
    [string]$LabRoot = '',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$ArtifactsPath = '',
    [string]$FixtureArtifacts = '',
    [string]$Filter = '',
    [switch]$Full
)

$ErrorActionPreference = 'Stop'

function Resolve-RepoRoot {
    param([string]$Explicit)
    if (-not [string]::IsNullOrWhiteSpace($Explicit)) {
        return (Resolve-Path -LiteralPath $Explicit).Path
    }

    $cursor = $PSScriptRoot
    while ($cursor) {
        if (Test-Path (Join-Path $cursor 'HIS.Portal.slnx')) { return $cursor }
        $parent = Split-Path $cursor -Parent
        if ($parent -eq $cursor) { break }
        $cursor = $parent
    }

    throw "HIS.Portal.slnx was not found above $PSScriptRoot; pass -Root."
}

function Invoke-Dotnet {
    param([string[]]$Arguments, [string]$LogPath, [string]$What)
    Write-Host "==> $What"
    & $script:DotNet @Arguments 2>&1 | Tee-Object -FilePath $LogPath
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "$What failed with exit code $code; see $LogPath"
    }
    return $code
}

$root = Resolve-RepoRoot -Explicit $Root
$script:DotNet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $script:DotNet)) { throw "dotnet not found at $script:DotNet" }

if ([string]::IsNullOrWhiteSpace($LabRoot)) {
    $LabRoot = Join-Path (Join-Path ([System.IO.Path]::GetPathRoot($root)) 'HIS.Portal-S3-Lab') ("s3-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
$LabRoot = [System.IO.Path]::GetFullPath($LabRoot)
$rootFull = [System.IO.Path]::GetFullPath($root).TrimEnd('\', '/')
if ($LabRoot.TrimEnd('\', '/') -eq $rootFull -or $LabRoot.StartsWith($rootFull + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "The lab must be outside the repository: $LabRoot"
}
if ([string]::IsNullOrWhiteSpace($ArtifactsPath)) { $ArtifactsPath = Join-Path $LabRoot 'artifacts' }
$ArtifactsPath = [System.IO.Path]::GetFullPath($ArtifactsPath)
if ([string]::IsNullOrWhiteSpace($FixtureArtifacts)) { $FixtureArtifacts = Join-Path $LabRoot 'fixtures-artifacts' }
$FixtureArtifacts = [System.IO.Path]::GetFullPath($FixtureArtifacts)

foreach ($candidate in @($LabRoot, $ArtifactsPath, $FixtureArtifacts)) {
    $candidateFull = [System.IO.Path]::GetFullPath($candidate).TrimEnd('\', '/')
    if ($candidateFull -eq $rootFull -or $candidateFull.StartsWith($rootFull + [System.IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Build/lab output must stay outside the repository: $candidate"
    }
}

$logs = Join-Path $LabRoot 'logs'
$results = Join-Path $LabRoot ("results\{0}-s3-{1}" -f $Configuration.ToLowerInvariant(), (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $logs, $results, $ArtifactsPath, $FixtureArtifacts -Force | Out-Null

$nugetConfig = Join-Path $LabRoot 'NuGet.config'
if (-not (Test-Path $nugetConfig)) {
    $fallback = if (Test-Path 'F:\nuget\.nuget\packages') { '<fallbackPackageFolders><clear /><add key="read-only-archive" value="F:\nuget\.nuget\packages" /></fallbackPackageFolders>' } else { '' }
    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources><clear /><add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" /></packageSources>
  <config><add key="globalPackagesFolder" value="$(($LabRoot -replace '\\','/'))/nuget/packages" /></config>
  $fallback
</configuration>
"@ | Set-Content -Path $nugetConfig -Encoding UTF8
}
Write-Host "Repo     : $root"
Write-Host "Lab      : $LabRoot"
Write-Host "Config   : $Configuration"
Write-Host "Artifacts: $ArtifactsPath"
Write-Host "Results  : $results"

$platform = 'x64'
$rid = 'win-x64'
$fixtures = @(
    @{ Name = 'V1'; Project = Join-Path $root 'tests\fixtures\HIS.Portal.Fixtures.Neutral.V1\HIS.Portal.Fixtures.Neutral.V1.csproj' },
    @{ Name = 'V2'; Project = Join-Path $root 'tests\fixtures\HIS.Portal.Fixtures.Neutral.V2\HIS.Portal.Fixtures.Neutral.V2.csproj' }
)

foreach ($fixture in $fixtures) {
    if (-not (Test-Path $fixture.Project)) { throw "Fixture project missing: $($fixture.Project)" }
    $log = Join-Path $logs ("build-{0}-fixture-{1}.log" -f $Configuration.ToLowerInvariant(), $fixture.Name)
    Invoke-Dotnet -What "restore neutral fixture $($fixture.Name)" -LogPath $log -Arguments @(
        'restore', $fixture.Project, '--configfile', $nugetConfig,
        "-p:Platform=$platform", "-p:ArtifactsPath=$FixtureArtifacts", "-p:RuntimeIdentifier=$rid", '--disable-parallel'
    ) | Out-Null
    Invoke-Dotnet -What "build neutral fixture $($fixture.Name)" -LogPath $log -Arguments @(
        'build', $fixture.Project, '-c', $Configuration, '--no-restore',
        "-p:Platform=$platform", "-p:ArtifactsPath=$FixtureArtifacts", "-p:RuntimeIdentifier=$rid", '-m:1'
    ) | Out-Null
}

$testProject = Join-Path $root 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj'
if (-not (Test-Path $testProject)) { throw "S3 test project missing: $testProject" }
$s3Log = Join-Path $logs ("s3-{0}.log" -f $Configuration.ToLowerInvariant())
Invoke-Dotnet -What 'restore S3 test project' -LogPath $s3Log -Arguments @(
    'restore', $testProject, '--configfile', $nugetConfig,
    "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", "-p:RuntimeIdentifier=$rid", '--disable-parallel'
) | Out-Null
Invoke-Dotnet -What 'build S3 test project' -LogPath $s3Log -Arguments @(
    'build', $testProject, '-c', $Configuration, '--no-restore',
    "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", "-p:RuntimeIdentifier=$rid", '-m:1'
) | Out-Null

$env:HIS_PORTAL_S3_LAB = $LabRoot
$env:HIS_PORTAL_S3_ROOT = $root
$env:HIS_PORTAL_S3_CONFIG = $Configuration
$env:HIS_PORTAL_S3_FIXTURE_ARTIFACTS = $FixtureArtifacts
$env:DOTNET_HOST_PATH = $script:DotNet
$env:HIS_PORTAL_S1_LAB = Join-Path $LabRoot ("s1-lab-" + $Configuration.ToLowerInvariant())
$env:HIS_PORTAL_S2_TEST_ROOT = Join-Path $LabRoot ("s2-stores-" + $Configuration.ToLowerInvariant())
$env:HIS_PORTAL_S2_DRIVER = Join-Path $ArtifactsPath ("bin\HIS.Portal.TestDriver\{0}\HIS.Portal.TestDriver.exe" -f $(if ($Configuration -eq 'Debug') { 'debug' } else { 'release' }))

$testArguments = @(
    'test', $testProject, '-c', $Configuration, '--no-build', '--no-restore',
    "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", "-p:RuntimeIdentifier=$rid",
    '--logger', "trx;LogFileName=s3-$($Configuration.ToLowerInvariant()).trx",
    '--results-directory', $results
)
if (-not [string]::IsNullOrWhiteSpace($Filter)) { $testArguments += @('--filter', $Filter) }
Invoke-Dotnet -What "run S3 tests ($Configuration)" -LogPath $s3Log -Arguments $testArguments | Out-Null

if ($Full) {
    $solutionProjects = Select-String -Path (Join-Path $root 'HIS.Portal.slnx') -Pattern 'Project Path="([^"]+\.csproj)"' -AllMatches |
        ForEach-Object { $_.Matches } | ForEach-Object { $_.Groups[1].Value }
    if ($solutionProjects.Count -eq 0) { throw 'No solution projects were found in HIS.Portal.slnx' }

    foreach ($relative in $solutionProjects) {
        $project = Join-Path $root $relative
        $leaf = Split-Path $project -Leaf
        $buildLog = Join-Path $logs ("build-{0}-{1}.log" -f $Configuration.ToLowerInvariant(), $leaf)
        Invoke-Dotnet -What "restore $relative" -LogPath $buildLog -Arguments @(
            'restore', $project, '--configfile', $nugetConfig,
            "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", "-p:RuntimeIdentifier=$rid", '--disable-parallel'
        ) | Out-Null
        Invoke-Dotnet -What "build $relative" -LogPath $buildLog -Arguments @(
            'build', $project, '-c', $Configuration, '--no-restore',
            "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", "-p:RuntimeIdentifier=$rid", '-m:1'
        ) | Out-Null
    }

    $allTestProjects = @(
        @{ Name = 'baseline';  Project = 'tests\HIS.Portal.Tests\HIS.Portal.Tests.csproj';
           Extra = @("-p:RuntimeIdentifier=$rid"); Run = @('-r', $rid) },
        @{ Name = 'unit';      Project = 'tests\HIS.Portal.Tests.Unit\HIS.Portal.Tests.Unit.csproj';
           Extra = @("-p:RuntimeIdentifier=$rid"); Run = @('-r', $rid) },
        @{ Name = 'packaging'; Project = 'tests\HIS.Portal.Tests.Packaging\HIS.Portal.Tests.Packaging.csproj';
           Extra = @("-p:RuntimeIdentifier=$rid"); Run = @('-r', $rid) },
        @{ Name = 'state';     Project = 'tests\HIS.Portal.Tests.State\HIS.Portal.Tests.State.csproj';
           Extra = @(); Run = @(); NoRid = $true },
        @{ Name = 'runtime';   Project = 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj';
           Extra = @("-p:RuntimeIdentifier=$rid"); Run = @('-r', $rid) }
    )

    foreach ($entry in $allTestProjects) {
        if ($entry.NoRid) {
            $stateProject = Join-Path $root $entry.Project
            $stateLog = Join-Path $logs ("test-{0}-{1}.log" -f $Configuration.ToLowerInvariant(), $entry.Name)
            Invoke-Dotnet -What 'restore State tests without RID' -LogPath $stateLog -Arguments @(
                'restore', $stateProject, '--configfile', $nugetConfig,
                "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", '--disable-parallel'
            ) | Out-Null
            Invoke-Dotnet -What 'build State tests without RID' -LogPath $stateLog -Arguments @(
                'build', $stateProject, '-c', $Configuration, '--no-restore',
                "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath", '-m:1'
            ) | Out-Null
            $env:HIS_PORTAL_S2_DRIVER = Join-Path $ArtifactsPath ("bin\HIS.Portal.TestDriver\{0}\HIS.Portal.TestDriver.exe" -f $(if ($Configuration -eq 'Debug') { 'debug' } else { 'release' }))
        }

        $arguments = @(
            'test', (Join-Path $root $entry.Project), '-c', $Configuration, '--no-build', '--no-restore',
            "-p:Platform=$platform", "-p:ArtifactsPath=$ArtifactsPath"
        ) + $entry.Extra + $entry.Run + @(
            '--logger', "trx;LogFileName=$($entry.Name).trx", '--results-directory', $results
        )
        $testLog = Join-Path $logs ("test-{0}-{1}.log" -f $Configuration.ToLowerInvariant(), $entry.Name)
        Invoke-Dotnet -What "run $($entry.Name) tests" -LogPath $testLog -Arguments $arguments | Out-Null
    }

    $packageTool = Get-ChildItem -Path (Join-Path $ArtifactsPath 'bin\HIS.Portal.PackageTool') -Filter 'HIS.Portal.PackageTool.dll' -Recurse |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
    if ($null -eq $packageTool) { throw 'HIS.Portal.PackageTool.dll was not built' }
    $vectors = Join-Path $LabRoot 'vectors'
    New-Item -ItemType Directory -Path $vectors -Force | Out-Null
    $vectorLog = Join-Path $logs 'vectors.log'
    Invoke-Dotnet -What 'S1 signature vectors (49)' -LogPath $vectorLog -Arguments @(
        $packageTool.FullName, 'vectors', '--out', $vectors
    ) | Out-Null
}

Write-Host ''
Write-Host 'S3 VERIFICATION: PASS' -ForegroundColor Green
Write-Host "TRX/logs: $results ; $logs"
exit 0
