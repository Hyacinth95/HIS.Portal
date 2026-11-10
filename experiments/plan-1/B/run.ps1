<#
.SYNOPSIS
  PLAN-1-B: build the neutral package, generate an in-memory test PKI, produce all
  signed/tampered vectors with the official NuGet author-signing API, verify them, and
  write results/B.json.

.DESCRIPTION
  No OS trust store is written. No network service is used for verification. The test
  root is a CustomRootTrust anchor supplied only inside the verification process.
  Build outputs, certificates, packages and logs go to D:\HIS.Portal-Plan1-Lab.
#>
[CmdletBinding()]
param(
    [string]$LabRoot = 'D:\HIS.Portal-Plan1-Lab',
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$plan1 = Split-Path -Parent $PSScriptRoot
$results = Join-Path $plan1 'results'
$artifacts = Join-Path $LabRoot 'artifacts'
$vectors = Join-Path $artifacts 'vectors'
$certs = Join-Path $LabRoot 'certs'
$logs = Join-Path $LabRoot 'logs'
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$password = 'Plan1Test!234'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$log = Join-Path $logs "B-run-$stamp.log"

foreach ($dir in @($artifacts, $vectors, $certs, $logs, $results)) {
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
}

function Invoke-Step {
    param([string]$Name, [scriptblock]$Action)
    Write-Host "== $Name =="
    & $Action 2>&1 | Tee-Object -FilePath $log -Append
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed with exit code $LASTEXITCODE"
    }
}

"PLAN-1-B run $stamp" | Tee-Object -FilePath $log
"dotnet=$dotnet" | Tee-Object -FilePath $log -Append
"lab=$LabRoot" | Tee-Object -FilePath $log -Append

Invoke-Step 'build CertTool' {
    & $dotnet build (Join-Path $PSScriptRoot 'CertTool\Plan1.B.CertTool.csproj') -c $Configuration -v q
}
Invoke-Step 'build Signer' {
    & $dotnet build (Join-Path $PSScriptRoot 'Signer\Plan1.B.Signer.csproj') -c $Configuration -v q
}
Invoke-Step 'build Verify' {
    & $dotnet build (Join-Path $PSScriptRoot 'Verify\Plan1.B.Verify.csproj') -c $Configuration -v q
}
Invoke-Step 'pack neutral base package' {
    $probe = Join-Path $PSScriptRoot '_probe\Plan1.SignProbe.csproj'
    Remove-Item (Join-Path $artifacts 'Plan1.SignProbe.1.0.0.nupkg') -Force -ErrorAction SilentlyContinue
    & $dotnet pack $probe -c $Configuration -o $artifacts -v q
}
Invoke-Step 'generate test PKI (in-memory, D: files only)' {
    Remove-Item (Join-Path $certs '*') -Recurse -Force -ErrorAction SilentlyContinue
    & (Join-Path $LabRoot "bin\Plan1.B.CertTool\$Configuration\net10.0\Plan1.B.CertTool.exe") $certs $password
}

$certTool = Join-Path $LabRoot "bin\Plan1.B.CertTool\$Configuration\net10.0\Plan1.B.CertTool.exe"
$signer = Join-Path $LabRoot "bin\Plan1.B.Signer\$Configuration\net10.0\Plan1.B.Signer.exe"
$verify = Join-Path $LabRoot "bin\Plan1.B.Verify\$Configuration\net10.0\Plan1.B.Verify.exe"
$basePackage = Join-Path $artifacts 'Plan1.SignProbe.1.0.0.nupkg'

Invoke-Step 'sign vectors with official NuGet.Packaging author-signing API' {
    Remove-Item (Join-Path $vectors '*') -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item $basePackage (Join-Path $vectors 'unsigned.nupkg')
    foreach ($name in 'allowed', 'other', 'revoked', 'shortlived') {
        & $signer $basePackage (Join-Path $vectors "$name.nupkg") (Join-Path $certs "$name.pfx") $password
    }
    & $signer $basePackage (Join-Path $vectors 'rogue-root.nupkg') (Join-Path $certs 'rogue.pfx') $password --self-signed

    Copy-Item (Join-Path $vectors 'other.nupkg') (Join-Path $vectors 'other-publisher.nupkg')
    Copy-Item (Join-Path $vectors 'shortlived.nupkg') (Join-Path $vectors 'offline-expired.nupkg')
    Copy-Item (Join-Path $vectors 'allowed.nupkg') (Join-Path $vectors 'revocation-stale.nupkg')
}

Invoke-Step 'produce corrupted-signature vector' {
    & $verify --corrupt-signature (Join-Path $vectors 'allowed.nupkg') (Join-Path $vectors 'bad-signature.nupkg')
}
Invoke-Step 'produce content-tampered vector' {
    & $verify --tamper-content (Join-Path $vectors 'allowed.nupkg') (Join-Path $vectors 'content-tampered.nupkg')
}

Invoke-Step 'verify all vectors' {
    & $verify --certs $certs --vectors $vectors --out (Join-Path $results 'B.json')
}

Write-Host "PLAN-1-B finished. Log: $log"
Write-Host "Result: $(Join-Path $results 'B.json')"
