#requires -Version 7.4
param(
  [switch]$EnableRasterTitles,
  [switch]$Native,
  [switch]$TestCycle,
  [switch]$Probe,
  [string]$RuntimeRoot
)
$ErrorActionPreference = 'Stop'
if ($EnableRasterTitles -and $Native) { throw 'Choose -EnableRasterTitles or -Native, not both.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$exe = Join-Path $root 'artifacts\bin\HIS.Portal.Host\release_win-x64\HIS.Portal.Host.exe'
if (-not (Test-Path $exe)) { throw "Host build not found: $exe`nBuild it first: dotnet build src/HIS.Portal.Host/HIS.Portal.Host.csproj -c Release -r win-x64 --self-contained false" }
if ([string]::IsNullOrWhiteSpace($RuntimeRoot)) {
  $RuntimeRoot = Join-Path $root 'artifacts\runtime\host-raster-preview'
}
$store = Join-Path $RuntimeRoot 'store'
$logs = Join-Path $RuntimeRoot 'logs'
New-Item -ItemType Directory -Force $store, $logs | Out-Null
$environment = @{
  HIS_PORTAL_RASTER_TITLES = if ($EnableRasterTitles) { '1' } else { '0' }
  HIS_PORTAL_RASTER_TITLE_CYCLE = if ($TestCycle) { '1' } else { '0' }
  HIS_PORTAL_RASTER_PROBE = if ($Probe) { '1' } else { '0' }
}
$p = Start-Process -FilePath $exe -ArgumentList @('--no-plugins','--nonproduction-lab','--store-root',$store,'--diagnostics-dir',$logs) -Environment $environment -PassThru
[pscustomobject]@{ Pid = $p.Id; Exe = $exe; StoreRoot = $store; DiagnosticsDirectory = $logs; RasterTitles = [bool]$EnableRasterTitles; TestCycle = [bool]$TestCycle; Probe = [bool]$Probe } | Format-List
