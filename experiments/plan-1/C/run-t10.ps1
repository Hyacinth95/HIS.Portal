#requires -Version 7.0
<#
.SYNOPSIS
  PLAN-1-C T10/T10a/T10b readiness supplement. Runs the original 16-check C regression to a
  separate result file, then the 9-check T10 suite, preserving results/C.json and all previous
  A/B/C evidence.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$RunId,
    [string]$LabRoot
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$here = $PSScriptRoot
$plan1Root = Split-Path $here -Parent
if (-not $LabRoot) {
    $LabRoot = if ($env:PLAN1_LAB_ROOT) { $env:PLAN1_LAB_ROOT } else { 'D:\HIS.Portal-Plan1-Lab' }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
if (-not $RunId) { $RunId = $stamp }
$results = Join-Path $plan1Root 'results'
$logs = Join-Path $LabRoot 'logs'
$log = Join-Path $logs "C-T10-$stamp.log"
$harness = Join-Path $LabRoot "bin\Plan1.C.Harness\$Configuration\net10.0\Plan1.C.Harness.exe"
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$project = Join-Path $here 'src\Plan1.C.Harness\Plan1.C.Harness.csproj'

New-Item -ItemType Directory -Force -Path $logs, $results | Out-Null

function Write-Log {
    param([string]$Message)
    Write-Host $Message
    Add-Content -LiteralPath $log -Value $Message -Encoding utf8
}

Write-Log '==============================================================================='
Write-Log "PLAN-1-C T10 readiness supplement  $stamp"
Write-Log "lab=$LabRoot"
Write-Log "results(C.json preserved)=$results\C.json"
Write-Log "regression result=$results\C-regression.json"
Write-Log "T10 result=$results\C-T10.json"
Write-Log "transcript=$log"

if (-not (Test-Path $dotnet)) { throw "dotnet not found: $dotnet" }

Write-Log '--- build ---------------------------------------------------------------'
$build = & $dotnet build $project -c $Configuration --nologo 2>&1
$buildExit = $LASTEXITCODE
foreach ($line in $build) { Write-Log ([string]$line) }
if ($buildExit -ne 0) {
    Write-Log "FATAL: build exit $buildExit"
    exit $buildExit
}

if (-not (Test-Path $harness)) { throw "harness not found: $harness" }

# 1) Original C regression: 16 checks, separate result/evidence; never touches results/C.json.
$regressionResults = Join-Path $results 'C-regression.json'
$regressionEvidence = Join-Path $LabRoot "C\regression\$stamp"
Write-Log ''
Write-Log '--- original C regression (16 checks) ----------------------------------'
$regOut = & $harness run-all --results $regressionResults --evidence-root $regressionEvidence `
    --lab-root $LabRoot --run-id "$stamp-regression" --dotnet-exe $dotnet 2>&1
$regressionExit = $LASTEXITCODE
foreach ($line in $regOut) { Write-Log ([string]$line) }
Write-Log "regression exit=$regressionExit"

$regJson = Get-Content -LiteralPath $regressionResults -Raw | ConvertFrom-Json
$regPass = [int]$regJson.summary.pass
$regFail = [int]$regJson.summary.fail
$regBlocked = [int]$regJson.summary.blocked
if ($regressionExit -ne 0 -or $regPass -ne 16 -or $regFail -ne 0 -or $regBlocked -ne 0) {
    Write-Log 'FATAL: original C regression did not stay 16/16'
    exit 2
}

# 2) T10 supplement: 8 checks, real child kills and route-gate evidence.
$t10Results = Join-Path $results 'C-T10.json'
$t10Evidence = Join-Path $LabRoot "C\T10\$stamp"
Write-Log ''
Write-Log '--- T10/T10a/T10b supplement (9 checks) --------------------------------'
$t10Out = & $harness t10-run --results $t10Results --evidence-root $t10Evidence `
    --lab-root $LabRoot --run-id $stamp --dotnet-exe $dotnet `
    --regression-results $regressionResults 2>&1
$t10Exit = $LASTEXITCODE
foreach ($line in $t10Out) { Write-Log ([string]$line) }
Write-Log "T10 exit=$t10Exit"

$t10Json = Get-Content -LiteralPath $t10Results -Raw | ConvertFrom-Json
Write-Log ''
Write-Log ("T10 summary: pass={0} fail={1} blocked={2} total={3}" -f `
    $t10Json.summary.pass, $t10Json.summary.fail, $t10Json.summary.blocked, $t10Json.summary.total)
Write-Log ("regression: pass={0} fail={1} blocked={2}" -f $regPass, $regFail, $regBlocked)
Write-Log "T10 evidence: $t10Evidence"
Write-Log "regression evidence: $regressionEvidence"

if ($t10Exit -ne 0 -or [int]$t10Json.summary.fail -ne 0 -or [int]$t10Json.summary.blocked -ne 0) {
    Write-Log 'RESULT: FAIL'
    exit 2
}

Write-Log ("RESULT: PASS (T10 {0}/{1}; original C regression {2}/{3})" -f `
    $t10Json.summary.pass, $t10Json.summary.total, $regPass, ($regPass + $regFail + $regBlocked))
exit 0
