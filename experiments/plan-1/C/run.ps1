#requires -Version 7.0
<#
.SYNOPSIS
  PLAN-1-C: one-shot build + run of the synthetic persistence / concurrency / rollback
  experiment. Builds into the D: lab, runs every scenario, prints the summary and writes
  results/C.json plus inspectable evidence.

.EXAMPLE
  pwsh -NoProfile -File .\run.ps1
  pwsh -NoProfile -File .\run.ps1 -NoBuild -RunId demo-1
#>
[CmdletBinding()]
param(
    [switch]$NoBuild,
    [string]$Configuration = 'Release',
    [string]$RunId,
    [string]$ResultsPath,
    [string]$EvidenceRoot
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$here = $PSScriptRoot
$plan1Root = Split-Path $here -Parent
if (-not $ResultsPath) { $ResultsPath = Join-Path $plan1Root 'results\C.json' }

$labRoot = if ($env:PLAN1_LAB_ROOT) { $env:PLAN1_LAB_ROOT } else { 'D:\HIS.Portal-Plan1-Lab' }
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $RunId) { $RunId = $stamp }
if (-not $EvidenceRoot) { $EvidenceRoot = Join-Path $labRoot "C\evidence\$RunId" }

$logDirectory = Join-Path $labRoot 'logs'
$logPath = Join-Path $logDirectory "C-$stamp.log"
New-Item -ItemType Directory -Force -Path $logDirectory | Out-Null
New-Item -ItemType Directory -Force -Path $EvidenceRoot | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path $ResultsPath -Parent) | Out-Null

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
}

function Write-Log {
    param([string]$Message)
    Write-Host $Message
    Add-Content -LiteralPath $logPath -Value $Message -Encoding utf8
}

function Invoke-Captured {
    param([string]$FilePath, [string[]]$Arguments)
    $output = & $FilePath @Arguments 2>&1
    $exit = $LASTEXITCODE
    foreach ($line in $output) {
        Write-Log ([string]$line)
    }
    return $exit
}

Write-Log '==============================================================================='
Write-Log "PLAN-1-C isolation experiment (synthetic data only)  $stamp"
Write-Log "repo        : $plan1Root"
Write-Log "lab root    : $labRoot"
Write-Log "evidence    : $EvidenceRoot"
Write-Log "results     : $ResultsPath"
Write-Log "transcript  : $logPath"
Write-Log "run id      : $RunId"
Write-Log "dotnet      : $dotnet"
Write-Log "powershell  : $($PSVersionTable.PSVersion)"
Write-Log ''

try {
    $volume = Get-CimInstance Win32_Volume -Filter "DriveLetter = 'D:'" -ErrorAction Stop |
        Select-Object DriveLetter, FileSystem, Label, SerialNumber, Capacity, FreeSpace
    Write-Log ("volume      : D: filesystem={0} label={1} serial={2}" -f $volume.FileSystem, $volume.Label, $volume.SerialNumber)
}
catch {
    Write-Log ("volume      : D: (Win32_Volume query unavailable: {0})" -f $_.Exception.Message)
}

$dotnetVersion = (& $dotnet --version 2>&1 | Out-String).Trim()
Write-Log "dotnet sdk  : $dotnetVersion"
Write-Log ''

$project = Join-Path $here 'src\Plan1.C.Harness\Plan1.C.Harness.csproj'
if (-not (Test-Path -LiteralPath $project)) {
    Write-Log "FATAL: project not found: $project"
    exit 1
}

if (-not $NoBuild) {
    Write-Log '--- build ---------------------------------------------------------------'
    $buildExit = Invoke-Captured -FilePath $dotnet -Arguments @(
        'build', $project, '-c', $Configuration, '--nologo'
    )
    if ($buildExit -ne 0) {
        Write-Log "FATAL: build failed with exit code $buildExit"
        exit $buildExit
    }
}
else {
    Write-Log '--- build skipped (-NoBuild) -------------------------------------------'
}

$harness = Join-Path $labRoot "bin\Plan1.C.Harness\$Configuration\net10.0\Plan1.C.Harness.exe"
if (-not (Test-Path -LiteralPath $harness)) {
    $candidate = Get-ChildItem -Path (Join-Path $labRoot "bin\Plan1.C.Harness\$Configuration") -Recurse -Filter 'Plan1.C.Harness.exe' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($candidate) { $harness = $candidate.FullName }
}
if (-not (Test-Path -LiteralPath $harness)) {
    Write-Log "FATAL: harness executable not found under $labRoot\bin\Plan1.C.Harness\$Configuration"
    exit 1
}
Write-Log "harness     : $harness"
Write-Log ''

Write-Log '--- scenarios -----------------------------------------------------------'
$harnessArgs = @(
    'run-all',
    '--results', $ResultsPath,
    '--evidence-root', $EvidenceRoot,
    '--lab-root', $labRoot,
    '--run-id', $RunId,
    '--dotnet-exe', $dotnet
)
$harnessExit = Invoke-Captured -FilePath $harness -Arguments $harnessArgs
Write-Log ''
Write-Log "harness exit code: $harnessExit"

if (-not (Test-Path -LiteralPath $ResultsPath)) {
    Write-Log "FATAL: results file was not written: $ResultsPath"
    exit 1
}

Write-Log ''
Write-Log '--- result summary ------------------------------------------------------'
$results = Get-Content -LiteralPath $ResultsPath -Raw | ConvertFrom-Json
foreach ($check in $results.checks) {
    Write-Log ("{0,-4} {1,-7} {2}" -f $check.id, $check.status, $check.title)
}
Write-Log ("summary: pass={0} fail={1} blocked={2} total={3}" -f `
    $results.summary.pass, $results.summary.fail, $results.summary.blocked, $results.summary.total)
Write-Log "authoritative generations per check:"
foreach ($check in $results.checks) {
    $authoritative = $check.evidence.authoritativeVersion
    if ($authoritative) { Write-Log ("  {0,-4} {1}" -f $check.id, $authoritative) }
}
Write-Log ''
Write-Log "results  : $ResultsPath"
Write-Log "evidence : $EvidenceRoot"
Write-Log "log      : $logPath"

if ($harnessExit -ne 0) {
    Write-Log 'RESULT: FAIL (see checks above)'
    exit $harnessExit
}

Write-Log 'RESULT: PASS (all checks)'
exit 0
