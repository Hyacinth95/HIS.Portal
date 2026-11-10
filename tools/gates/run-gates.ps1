param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab',
    [string]$Publish = '',
    [string]$Design = '',
    [string]$GateExe = ''
)

$ErrorActionPreference = 'Stop'
$dotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft/dotnet/dotnet.exe'
if (-not (Test-Path $dotnet)) { throw "dotnet not found: $dotnet" }
if ([string]::IsNullOrWhiteSpace($Publish)) { $Publish = Join-Path $LabRoot 'publish\host' }
if ([string]::IsNullOrWhiteSpace($Design)) { $Design = Join-Path $Root 'docs\architecture\portal-platform-implementation-design.md' }
if ([string]::IsNullOrWhiteSpace($GateExe)) {
    $found = Get-ChildItem (Join-Path $LabRoot 'artifacts') -Filter 'HIS.Portal.Gates.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $GateExe = $found.FullName }
}
if ([string]::IsNullOrWhiteSpace($GateExe) -or -not (Test-Path $GateExe)) {
    throw "Gate executable not found; build tools/HIS.Portal.Gates first."
}

$gateLog = Join-Path $LabRoot 'gates'
New-Item -ItemType Directory -Path $gateLog -Force | Out-Null

$results = @()
function Run-Gate([string]$name, [string[]]$extra) {
    $json = Join-Path $gateLog "$name.json"
    $log = Join-Path $gateLog "$name.log"
    $arguments = @($name, '--root', $Root, '--json', $json) + $extra
    & $GateExe @arguments 2>&1 | Tee-Object -FilePath $log
    $code = $LASTEXITCODE
    $script:results += [pscustomobject]@{ Gate = $name; ExitCode = $code; Json = $json; Log = $log }
    Write-Host ("{0}: exit={1}" -f $name, $code)
}

Run-Gate 'G1' @('--artifacts', (Join-Path $LabRoot 'artifacts'))
Run-Gate 'G2' @('--assemblies', $Publish)
Run-Gate 'G3' @('--assemblies', $Publish)
Run-Gate 'G4' @()
Run-Gate 'G5' @('--publish', $Publish)
Run-Gate 'DG-1' @('--design', $Design)

$failed = $results | Where-Object { $_.ExitCode -ne 0 }
$results | Format-Table Gate, ExitCode, Json -AutoSize | Out-String | Write-Host
if ($failed) {
    Write-Host "GATES: FAIL ($($failed.Count) gate(s))" -ForegroundColor Red
    exit 1
}

Write-Host 'GATES: PASS' -ForegroundColor Green
exit 0
