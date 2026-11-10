<#
.SYNOPSIS
  Reproduces the official `dotnet nuget sign` / `verify` certificate-chain limits on this
  machine. These are expected failures, recorded as evidence; the script itself succeeds
  only if the expected pattern is observed.
#>
[CmdletBinding()]
param(
    [string]$LabRoot = 'D:\HIS.Portal-Plan1-Lab'
)

$ErrorActionPreference = 'Stop'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$log = Join-Path $LabRoot 'logs\B-nuget-cli-probe.log'
$base = Join-Path $LabRoot 'artifacts\Plan1.SignProbe.1.0.0.nupkg'
$certs = Join-Path $LabRoot 'certs'

if (-not (Test-Path $base)) {
    throw "missing $base; run B/run.ps1 first"
}

"== CA-signed PFX via dotnet nuget sign --allow-untrusted-root ==" | Set-Content $log
$caOut = Join-Path $LabRoot 'artifacts\cli-ca'
Remove-Item $caOut -Recurse -Force -ErrorAction SilentlyContinue
& $dotnet nuget sign $base --certificate-path (Join-Path $certs 'allowed.pfx') `
    --certificate-password 'Plan1Test!234' --output $caOut --overwrite `
    --allow-untrusted-root -v n *>> $log
$caExit = $LASTEXITCODE
"CA_SIGN_EXIT=$caExit" | Tee-Object -FilePath $log -Append

"== self-signed PFX via dotnet nuget sign --allow-untrusted-root ==" | Add-Content $log
$selfOut = Join-Path $LabRoot 'artifacts\cli-self'
Remove-Item $selfOut -Recurse -Force -ErrorAction SilentlyContinue
& $dotnet nuget sign $base --certificate-path (Join-Path $certs 'rogue.pfx') `
    --certificate-password 'Plan1Test!234' --output $selfOut --overwrite `
    --allow-untrusted-root -v n *>> $log
$selfExit = $LASTEXITCODE
"SELF_SIGN_EXIT=$selfExit" | Tee-Object -FilePath $log -Append

"== dotnet nuget verify (no allow-untrusted switch) ==" | Add-Content $log
& $dotnet nuget verify (Join-Path $LabRoot 'artifacts\vectors\allowed.nupkg') -v n *>> $log
$verifyExit = $LASTEXITCODE
"VERIFY_EXIT=$verifyExit" | Tee-Object -FilePath $log -Append

Write-Host "CA_SIGN_EXIT=$caExit (expected 1)"
Write-Host "SELF_SIGN_EXIT=$selfExit (expected 0)"
Write-Host "VERIFY_EXIT=$verifyExit (expected 1)"
Write-Host "Log: $log"

if ($caExit -ne 1 -or $selfExit -ne 0 -or $verifyExit -ne 1) {
    throw 'unexpected official CLI behavior; re-read the log before trusting PLAN-1-B'
}

exit 0
