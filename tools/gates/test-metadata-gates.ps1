param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab',
    [string]$Publish = '',
    [string]$GateExe = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Publish)) { $Publish = Join-Path $LabRoot 'review-r1\publish\host' }
if ([string]::IsNullOrWhiteSpace($GateExe)) {
    $found = Get-ChildItem (Join-Path $LabRoot 'artifacts') -Filter 'HIS.Portal.Gates.exe' -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $GateExe = $found.FullName }
}
if ([string]::IsNullOrWhiteSpace($GateExe) -or -not (Test-Path $GateExe)) {
    throw "Gate executable not found; build tools/HIS.Portal.Gates first."
}
if (-not (Test-Path $Publish)) { throw "Publish directory not found: $Publish" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sampleRoot = Join-Path $LabRoot "metadata-negative-$stamp-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Path $sampleRoot -Force | Out-Null
$results = @()

$expected = @(
    'HIS.Portal.Host.dll',
    'HIS.Portal.SDK.dll',
    'HIS.Portal.SDK.Packaging.dll',
    'HIS.Portal.UI.Avalonia.dll',
    'HIS.Portal.State.dll',
    'HIS.Portal.Packaging.dll',
    'HIS.Portal.Updater.dll',
    'HIS.Portal.Runtime.dll'
)

function New-Sample([string]$name) {
    $path = Join-Path $sampleRoot $name
    New-Item -ItemType Directory -Path $path -Force | Out-Null
    return $path
}

function Add-Expected([string]$directory) {
    foreach ($file in $expected) {
        Copy-Item (Join-Path $Publish $file) (Join-Path $directory $file) -Force
    }
}

function Assert-Rejected([string]$gate, [string]$directory, [string]$expectedToken, [string]$caseName) {
    $json = Join-Path $sampleRoot "$gate-$caseName.json"
    $log = Join-Path $sampleRoot "$gate-$caseName.log"
    & $GateExe $gate --root $sampleRoot --assemblies $directory --json $json 2>&1 | Tee-Object -FilePath $log
    $code = $LASTEXITCODE
    if ($code -eq 0) { throw "$gate/$caseName unexpectedly passed." }
    if (-not (Select-String -Path $log -Pattern $expectedToken -Quiet)) {
        throw "$gate/$caseName rejected with exit $code but did not report $expectedToken."
    }
    $script:results += [pscustomobject]@{ Gate = $gate; Case = $caseName; ExitCode = $code; Token = $expectedToken }
    Write-Host "${gate}/${caseName}: rejected (exit=$code, token=$expectedToken)" -ForegroundColor Green
}

# Empty directory.
$empty = New-Sample 'empty'
Assert-Rejected 'G2' $empty 'NoAssemblies' 'empty'
Assert-Rejected 'G3' $empty 'NoAssemblies' 'empty'

# Corrupt PE image alongside the expected production assemblies.
$corrupt = New-Sample 'corrupt'
Add-Expected $corrupt
[System.IO.File]::WriteAllBytes((Join-Path $corrupt 'corrupt.dll'), [byte[]](1, 2, 3, 4, 5, 6, 7, 8, 9))
Assert-Rejected 'G2' $corrupt 'CorruptPeImage' 'corrupt-pe'
Assert-Rejected 'G3' $corrupt 'CorruptPeImage' 'corrupt-pe'

# Locked managed DLL: the gate must not silently skip an unreadable assembly.
$locked = New-Sample 'locked'
Add-Expected $locked
Copy-Item (Join-Path $Publish 'HIS.Portal.SDK.dll') (Join-Path $locked 'locked.dll') -Force
$lockPath = Join-Path $locked 'locked.dll'
$lockStream = [System.IO.File]::Open($lockPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::None)
try {
    Assert-Rejected 'G2' $locked 'UnreadableAssembly' 'locked-dll'
}
finally {
    $lockStream.Dispose()
}

# Native-only directory must still fail the expected-production-assembly check.
$nativeOnly = New-Sample 'native-only'
$native = Get-ChildItem $Publish -Filter '*.dll' | Where-Object { $_.Name -notlike 'HIS.Portal.*' -and $_.Name -notlike 'Avalonia*' } | Select-Object -First 1
if (-not $native) { throw 'No native DLL found in publish output for the native-only sample.' }
Copy-Item $native.FullName (Join-Path $nativeOnly $native.Name) -Force
Assert-Rejected 'G2' $nativeOnly 'ExpectedProductionAssemblyMissing' 'native-only'

$results | Format-Table Gate, Case, ExitCode, Token -AutoSize | Out-String | Write-Host
Write-Host "METADATA NEGATIVE: PASS (samples=$sampleRoot)" -ForegroundColor Green
exit 0
