param(
    [Parameter(Mandatory = $true)][string]$Root,
    [Parameter(Mandatory = $true)][string]$Configuration,
    [Parameter(Mandatory = $true)][string]$Artifacts,
    [Parameter(Mandatory = $true)][string]$HostOutput,
    [string]$RuntimeIdentifier = ''
)

$ErrorActionPreference = 'Stop'

function Resolve-PathValue([string]$value) {
    return [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($value))
}

$root = Resolve-PathValue $Root
$artifacts = Resolve-PathValue $Artifacts
$hostOutput = Resolve-PathValue $HostOutput
$configurationLower = $Configuration.ToLowerInvariant()
$ridSuffix = if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier)) { '' } else { "_$RuntimeIdentifier" }
$gateExe = Join-Path $artifacts "bin\HIS.Portal.Gates\$configurationLower$ridSuffix\HIS.Portal.Gates.exe"
if (-not (Test-Path $gateExe)) {
    $gateExe = Join-Path $artifacts "bin\HIS.Portal.Gates\$configurationLower\HIS.Portal.Gates.exe"
}

if (-not (Test-Path $gateExe)) {
    throw "S0 gates: executable not found under $artifacts\bin\HIS.Portal.Gates. The Host build-only ProjectReference should have built Gates before this target."
}

$logDirectory = Join-Path $artifacts 's0-verification'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null

function Invoke-Gate([string]$name, [string[]]$extra) {
    $json = Join-Path $logDirectory "$name.json"
    $log = Join-Path $logDirectory "$name.log"
    & $gateExe $name --root $root --json $json @extra 2>&1 | Tee-Object -FilePath $log
    $code = $LASTEXITCODE
    if ($code -ne 0) {
        throw "S0 gate $name failed with exit $code (log: $log)"
    }
}

try {
    Invoke-Gate 'G1' @('--artifacts', $artifacts)
    Invoke-Gate 'G2' @('--assemblies', $hostOutput)
    Invoke-Gate 'G3' @('--assemblies', $hostOutput)
    Invoke-Gate 'G4' @()
}
catch {
    Write-Error $_
    exit 1
}
