$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $repo 'artifacts\preview-build\bin\HIS.Portal.Host\debug\HIS.Portal.Host.exe'
if (-not (Test-Path $exe)) { throw "Candidate Host is not built. Run scripts\preview\bootstrap-nightly.ps1 and build to artifacts\preview-build first. Expected: $exe" }
$store = Join-Path $repo 'artifacts\preview-host-store'
$diag = Join-Path $repo 'artifacts\preview-host-diag'
New-Item -ItemType Directory -Force -Path $store, $diag | Out-Null
Start-Process -FilePath $exe -ArgumentList @('--no-plugins','--store-root',$store,'--diagnostics-dir',$diag,'--nonproduction-lab') -WorkingDirectory $repo
Write-Output "candidate Host: $exe"
