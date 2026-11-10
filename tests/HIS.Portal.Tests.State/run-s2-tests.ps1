<#
.SYNOPSIS
    Builds and runs the S2 authoritative-state tests in an isolated lab directory.

.DESCRIPTION
    Every invocation creates a unique directory under -LabRoot with its own artifacts,
    restore packages, store fixtures, logs and TRX results. It never writes into the
    repository artifacts, the shared NuGet archive, or another session's lab directory.

    The test projects are registered by the integrator. This script only relies on the
    ProjectReference graph (including tests/HIS.Portal.State.TestBuild) and never adds a
    test-hook property to the production State build.

.PARAMETER LabRoot
    Parent lab directory. Default: F:\HIS.Portal-S1-S2-Lab

.PARAMETER Configuration
    Build configuration. Default: Debug

.PARAMETER Filter
    Optional dotnet test --filter expression (for example FullyQualifiedName~P2_044).

.PARAMETER RunId
    Optional unique run name. Default: S2-yyyyMMdd-HHmmss-xxxxxx
#>
[CmdletBinding()]
param(
    [string]$LabRoot = 'F:\HIS.Portal-S1-S2-Lab',
    [string]$Configuration = 'Debug',
    [string]$Filter = '',
    [string]$RunId = ''
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$testProject = Join-Path $repoRoot 'tests\HIS.Portal.Tests.State\HIS.Portal.Tests.State.csproj'
$driverProject = Join-Path $repoRoot 'tests\HIS.Portal.TestDriver\HIS.Portal.TestDriver.csproj'
$nugetConfig = Join-Path $repoRoot 'NuGet.offline.config'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'

if (-not (Test-Path $dotnet)) {
    throw "User-level .NET SDK not found at '$dotnet'."
}
if (-not (Test-Path $testProject)) {
    throw "Test project not found at '$testProject'."
}

if ([string]::IsNullOrWhiteSpace($RunId)) {
    $RunId = 'S2-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + ([guid]::NewGuid().ToString('N').Substring(0, 6))
}

$runRoot = Join-Path $LabRoot $RunId
if (Test-Path $runRoot) {
    throw "Run directory already exists: '$runRoot'. Use a new -RunId."
}

$artifacts = Join-Path $runRoot 'artifacts'
$packages = Join-Path $runRoot 'packages'
$stores = Join-Path $runRoot 'stores'
$logs = Join-Path $runRoot 'logs'
$results = Join-Path $runRoot 'results'
foreach ($directory in @($runRoot, $artifacts, $packages, $stores, $logs, $results)) {
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
}

$configurationDirectory = $Configuration.ToLowerInvariant()
$driverExe = Join-Path $artifacts "bin\HIS.Portal.TestDriver\$configurationDirectory\HIS.Portal.TestDriver.exe"
$env:HIS_PORTAL_S2_TEST_ROOT = $stores
$env:HIS_PORTAL_S2_DRIVER = $driverExe

$summary = [ordered]@{
    schemaVersion = 1
    runId         = $RunId
    startedAtUtc  = (Get-Date).ToUniversalTime().ToString('O')
    repoRoot      = $repoRoot
    head          = (& git -C $repoRoot rev-parse HEAD 2>$null)
    dotnet        = (& $dotnet --version)
    os            = [System.Environment]::OSVersion.VersionString
    architecture  = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    labRoot       = (Resolve-Path $LabRoot).Path
    runRoot       = (Resolve-Path $runRoot).Path
    artifactsPath = $artifacts
    packagesPath  = $packages
    storesPath    = $stores
    logsPath      = $logs
    resultsPath   = $results
    driverPath    = $driverExe
    filter        = $Filter
    restoreExit   = $null
    buildExit     = $null
    testExit      = $null
    total         = 0
    passed        = 0
    failed        = 0
    skipped       = 0
    finishedAtUtc = $null
}

$restoreLog = Join-Path $logs 'restore.log'
Write-Host "== restore =="
$restoreArgs = @(
    'restore', $testProject,
    '--packages', $packages,
    '--configfile', $nugetConfig,
    '--nologo',
    '-p:Platform=x64',
    "-p:ArtifactsPath=$artifacts"
)
& $dotnet @restoreArgs 2>&1 | Tee-Object -FilePath $restoreLog
$summary.restoreExit = $LASTEXITCODE

$buildLog = Join-Path $logs 'build.log'
if ($summary.restoreExit -eq 0) {
    Write-Host "== build =="
    $buildArgs = @(
        'build', $testProject,
        '-c', $Configuration,
        '--no-restore',
        '--nologo',
        '-p:Platform=x64',
            "-p:ArtifactsPath=$artifacts"
    )
    & $dotnet @buildArgs 2>&1 | Tee-Object -FilePath $buildLog
    $summary.buildExit = $LASTEXITCODE
}
else {
    Set-Content -Path $buildLog -Value 'Skipped because restore failed.' -Encoding utf8
}

if ($summary.buildExit -eq 0 -and -not (Test-Path $driverExe)) {
    throw "Crash driver was not produced at '$driverExe'."
}

$testLog = Join-Path $logs 'dotnet-test.log'
if ($summary.buildExit -eq 0) {
    Write-Host "== test =="
    $trxName = 's2-' + $RunId + '.trx'
    $testArgs = @(
        'test', $testProject,
        '-c', $Configuration,
        '--no-build',
        '--no-restore',
        '--nologo',
        '-m:1',
        '--logger', "trx;LogFileName=$trxName",
        '--results-directory', $results,
        '-p:Platform=x64',
            "-p:ArtifactsPath=$artifacts"
    )
    if (-not [string]::IsNullOrWhiteSpace($Filter)) {
        $testArgs += @('--filter', $Filter)
    }

    & $dotnet @testArgs 2>&1 | Tee-Object -FilePath $testLog
    $summary.testExit = $LASTEXITCODE

    $trxPath = Join-Path $results $trxName
    if (Test-Path $trxPath) {
        try {
            [xml]$trx = Get-Content -Path $trxPath -Raw
            $counters = $trx.TestRun.ResultSummary.Counters
            $summary.total = [int]$counters.total
            $summary.passed = [int]$counters.passed
            $summary.failed = [int]$counters.failed
            $summary.skipped = [int]$counters.notExecuted
            $summary.trxPath = $trxPath
        }
        catch {
            Write-Warning "Could not parse TRX counters: $($_.Exception.Message)"
        }
    }
}
else {
    Set-Content -Path $testLog -Value 'Skipped because build failed.' -Encoding utf8
    if ($summary.testExit -eq $null) {
        $summary.testExit = 1
    }
}

$summary.finishedAtUtc = (Get-Date).ToUniversalTime().ToString('O')
$summaryPath = Join-Path $runRoot 'run-summary.json'
$summary | ConvertTo-Json -Depth 6 | Set-Content -Path $summaryPath -Encoding utf8

Write-Host ''
Write-Host "Run root : $runRoot"
Write-Host "Summary  : $summaryPath"
Write-Host ("Restore  : {0}; Build: {1}; Test: {2}" -f $summary.restoreExit, $summary.buildExit, $summary.testExit)
Write-Host ("Counters : total={0} passed={1} failed={2} skipped={3}" -f $summary.total, $summary.passed, $summary.failed, $summary.skipped)

if ($summary.testExit -ne 0) {
    exit $summary.testExit
}
exit 0
