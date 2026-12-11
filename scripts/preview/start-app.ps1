$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $repo 'artifacts\preview-build\bin\HIS.Portal.App\debug\HIS.Portal.App.exe'
if (-not (Test-Path $exe)) { throw "Candidate App is not built. Run scripts\preview\bootstrap-nightly.ps1 and build to artifacts\preview-build first. Expected: $exe" }
$profile = Join-Path $repo 'artifacts\preview-webview-profile'
Start-Process -FilePath $exe -ArgumentList @('--webview-profile',$profile) -WorkingDirectory $repo
Write-Output "candidate App: $exe"
