#requires -Version 7.0
param([ValidateSet('Host', 'App')][string]$Application = 'Host')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$manifestPath = Join-Path $root 'artifacts/main-build/provenance.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'Run scripts/build-main.ps1 first.' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
$revision = (& git -C $root rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $manifest.sourceCommit -ne $revision) { throw 'The published build does not match the current commit. Rebuild main first.' }
$applicationRoot = Join-Path $manifest.runDirectory $Application.ToLowerInvariant()
foreach ($output in $manifest.outputs | Where-Object { $_.path.StartsWith($Application.ToLowerInvariant() + '/') }) {
    if ((Get-FileHash -LiteralPath (Join-Path $manifest.runDirectory $output.path)).Hash -ne $output.sha256) { throw "Published file changed: $($output.path)" }
}
$exe = Join-Path $applicationRoot "HIS.Portal.$Application.exe"
$runtimeRoot = Join-Path $root "artifacts/manual-runtime/$Application"
if ($Application -eq 'Host') {
    $arguments = @('--no-plugins', '--nonproduction-lab', '--store-root', (Join-Path $runtimeRoot 'store'), '--diagnostics-dir', (Join-Path $runtimeRoot 'diagnostics'))
}
else { $arguments = @('--webview-profile', (Join-Path $runtimeRoot 'webview')) }
New-Item -ItemType Directory -Path $runtimeRoot -Force | Out-Null
$quotedArguments = @($arguments | ForEach-Object { '"' + $_ + '"' })
# This script is a user-invoked interactive launcher; the build script never calls it.
Start-Process -FilePath $exe -ArgumentList $quotedArguments -WorkingDirectory $applicationRoot
