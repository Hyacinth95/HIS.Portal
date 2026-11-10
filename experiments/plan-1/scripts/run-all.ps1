<#
.SYNOPSIS
  Runs the PLAN-1-A/B/C experiments in order and records the real exit code of each.

.DESCRIPTION
  Each workstream is executed in its own pwsh process so a failure in one does not hide
  the others. Transcripts are appended to D:\HIS.Portal-Plan1-Lab\logs\run-all-*.log and
  a machine-readable summary is written to experiments/plan-1/results/run-all-summary.json.
  This script does not modify production projects and does not commit anything.
#>
[CmdletBinding()]
param(
    [ValidateSet('A', 'B', 'C')]
    [string[]]$Only = @('A', 'B', 'C'),
    [string]$LabRoot = 'D:\HIS.Portal-Plan1-Lab'
)

$ErrorActionPreference = 'Stop'
$plan1 = Split-Path $PSScriptRoot -Parent
$logs = Join-Path $LabRoot 'logs'
$results = Join-Path $plan1 'results'
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$log = Join-Path $logs "run-all-$stamp.log"

New-Item -ItemType Directory -Force -Path $logs, $results | Out-Null

$scripts = [ordered]@{
    A = Join-Path $plan1 'A\run.ps1'
    B = Join-Path $plan1 'B\run.ps1'
    C = Join-Path $plan1 'C\run.ps1'
}

$summary = [System.Collections.Generic.List[object]]::new()
"PLAN-1 run-all $stamp" | Tee-Object -FilePath $log
"lab=$LabRoot" | Tee-Object -FilePath $log -Append

foreach ($name in $Only) {
    $script = $scripts[$name]
    if (-not (Test-Path $script)) {
        $summary.Add([pscustomobject]@{ workstream = $name; exitCode = $null; status = 'MISSING'; script = $script })
        "MISSING $name ($script)" | Tee-Object -FilePath $log -Append
        continue
    }

    "== $name : $script ==" | Tee-Object -FilePath $log -Append
    $out = Join-Path $logs "$name-runall-stdout-$stamp.txt"
    $err = Join-Path $logs "$name-runall-stderr-$stamp.txt"
    $process = Start-Process -FilePath $pwsh -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $script
    ) -NoNewWindow -Wait -PassThru -RedirectStandardOutput $out -RedirectStandardError $err

    foreach ($file in @($out, $err)) {
        if (Test-Path $file) {
            Get-Content -LiteralPath $file | Tee-Object -FilePath $log -Append | Out-Null
        }
    }

    $status = if ($process.ExitCode -eq 0) { 'PASS' } else { 'FAIL' }
    "RESULT $name exit=$($process.ExitCode) status=$status" | Tee-Object -FilePath $log -Append
    $summary.Add([pscustomobject]@{
        workstream = $name
        exitCode = $process.ExitCode
        status = $status
        script = $script
        stdout = $out
        stderr = $err
    })
}

$document = [pscustomobject]@{
    generatedAt = (Get-Date).ToString('O')
    labRoot = $LabRoot
    transcript = $log
    results = $summary
}
$document | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $results 'run-all-summary.json') -Encoding utf8NoBOM
$document | ConvertTo-Json -Depth 8 | Tee-Object -FilePath $log -Append

Write-Host "Transcript: $log"
Write-Host "Summary: $(Join-Path $results 'run-all-summary.json')"

$failed = $summary | Where-Object { $_.status -ne 'PASS' }
if ($failed) {
    exit 1
}

exit 0
