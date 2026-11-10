param(
    [Parameter(Mandatory = $true)][string]$Root,
    [Parameter(Mandatory = $true)][string]$Configuration,
    [Parameter(Mandatory = $true)][string]$Artifacts,
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [string]$RuntimeIdentifier = ''
)

$ErrorActionPreference = 'Stop'

function Resolve-PathValue([string]$value) {
    return [System.IO.Path]::TrimEndingDirectorySeparator([System.IO.Path]::GetFullPath($value))
}

$root = Resolve-PathValue $Root
$artifacts = Resolve-PathValue $Artifacts
$publish = Resolve-PathValue $PublishDir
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
$json = Join-Path $logDirectory 'G5.json'
$log = Join-Path $logDirectory 'G5.log'

& $gateExe G5 --root $root --publish $publish --json $json 2>&1 | Tee-Object -FilePath $log
if ($LASTEXITCODE -ne 0) {
    throw "S0 gate G5 failed with exit $LASTEXITCODE (log: $log)"
}
