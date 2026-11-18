$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$feed = 'https://nuget-feed-all.avaloniaui.net/v3/flat'
$dest = Join-Path $repo 'artifacts\nightly-feed'
$packages = @(
    @('avalonia','12.2.999-cibuild0101076-alpha'),
    @('avalonia.desktop','12.2.999-cibuild0101076-alpha'),
    @('avalonia.skia','12.2.999-cibuild0101076-alpha'),
    @('avalonia.controls.colorpicker','12.2.999-cibuild0101076-alpha'),
    @('avalonia.themes.fluent','12.2.999-cibuild0101076-alpha'),
    @('avalonia.controls.datagrid','12.2.999-cibuild0068044-alpha'),
    @('avalonia.remote.protocol','12.2.999-cibuild0101076-alpha'),
    @('avalonia.native','12.2.999-cibuild0101076-alpha'),
    @('avalonia.x11','12.2.999-cibuild0101076-alpha'),
    @('avalonia.harfbuzz','12.2.999-cibuild0101076-alpha'),
    @('avalonia.win32','12.2.999-cibuild0101076-alpha')
)
New-Item -ItemType Directory -Force -Path $dest | Out-Null
foreach ($item in $packages) {
    $id = $item[0]; $version = $item[1]
    $out = Join-Path $dest "$id.$version.nupkg"
    if (Test-Path $out) { continue }
    & curl.exe -L --max-time 180 -sS "$feed/$id/$version/$id.$version.nupkg" -o $out
    if ($LASTEXITCODE -ne 0 -or (Get-Item $out).Length -eq 0) { throw "Download failed: $id/$version" }
}
& 'C:\Users\Hyacinth\AppData\Local\Microsoft\dotnet\dotnet.exe' restore (Join-Path $repo 'HIS.Portal.slnx') --configfile (Join-Path $repo 'NuGet.config') --use-lock-file --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'restore failed' }
Write-Output "nightly feed ready: $dest"
