param(
    [string]$LabRoot = 'F:\HIS.Portal-S5-R1-Lab',
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (!(Test-Path $dotnet)) { $dotnet = 'dotnet' }
$artifacts = Join-Path $LabRoot 'artifacts'
$trx = Join-Path $LabRoot ("trx\" + $Configuration.ToLowerInvariant())
New-Item -ItemType Directory -Force $trx | Out-Null
$env:HIS_PORTAL_S3_ROOT = $repo
$env:HIS_PORTAL_S3_LAB = Join-Path $LabRoot ("s3lab-regression-" + $Configuration.ToLowerInvariant())

$projects = @(
    'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj',
    'tests\HIS.Portal.Tests.State\HIS.Portal.Tests.State.csproj',
    'tests\HIS.Portal.Tests.Packaging\HIS.Portal.Tests.Packaging.csproj',
    'tests\HIS.Portal.Tests.Unit\HIS.Portal.Tests.Unit.csproj',
    'tests\HIS.Portal.Tests\HIS.Portal.Tests.csproj'
)
foreach ($project in $projects) {
    & $dotnet build (Join-Path $repo $project) -c $Configuration -p:Platform=x64 -p:ArtifactsPath="$artifacts" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw "build failed: $project" }
}

$results = @()
function Invoke-Suite([string]$name, [string]$project, [string]$filter) {
    $log = Join-Path $trx ($name + '.console.log')
    $trxFile = Join-Path $trx ($name + '.trx')
    if (Test-Path $trxFile) { Remove-Item $trxFile -Force }
    $arguments = @(
        'test', (Join-Path $repo $project),
        '-c', $Configuration,
        '-p:Platform=x64',
        "-p:ArtifactsPath=$artifacts",
        '--no-build',
        '--nologo',
        '-v:q',
        '--logger', ("trx;LogFileName=" + [IO.Path]::GetFileName($trxFile)),
        '--results-directory', $trx
    )
    if ($filter) { $arguments += @('--filter', $filter) }
    & $dotnet @arguments 2>&1 | Tee-Object -FilePath $log | Out-Null
    $exit = $LASTEXITCODE
    if (!(Test-Path $trxFile)) { throw "suite $name produced no TRX (exit $exit); see $log" }
    [xml]$xml = Get-Content $trxFile -Raw
    $nodes = $xml.SelectNodes("//*[local-name()='UnitTestResult']")
    $passed = @($nodes | Where-Object { $_.outcome -eq 'Passed' }).Count
    $failed = @($nodes | Where-Object { $_.outcome -eq 'Failed' }).Count
    $skipped = @($nodes | Where-Object { $_.outcome -eq 'NotExecuted' -or $_.outcome -eq 'Skipped' }).Count
    $script:results += [pscustomobject]@{
        Suite = $name
        Trx = $trxFile
        ExitCode = $exit
        Total = $nodes.Count
        Passed = $passed
        Failed = $failed
        Skipped = $skipped
    }
    Write-Host ("{0}: total={1} passed={2} failed={3} skipped={4} exit={5}" -f $name, $nodes.Count, $passed, $failed, $skipped, $exit)
}

Invoke-Suite 'runtime-non-ui' 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj' 'FullyQualifiedName!~P2_051_052_HostTabTests&FullyQualifiedName!~P2_060_063_UiTests'
Invoke-Suite 'runtime-hosttab-ui' 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj' 'FullyQualifiedName~P2_051_052_HostTabTests'
Invoke-Suite 'runtime-s4-ui' 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj' 'FullyQualifiedName~P2_060_063_UiTests'
Invoke-Suite 'state' 'tests\HIS.Portal.Tests.State\HIS.Portal.Tests.State.csproj' ''
Invoke-Suite 'packaging' 'tests\HIS.Portal.Tests.Packaging\HIS.Portal.Tests.Packaging.csproj' ''
Invoke-Suite 'unit' 'tests\HIS.Portal.Tests.Unit\HIS.Portal.Tests.Unit.csproj' ''
Invoke-Suite 's0-tests' 'tests\HIS.Portal.Tests\HIS.Portal.Tests.csproj' ''

$summary = [ordered]@{
    schemaVersion = 1
    configuration = $Configuration
    at = (Get-Date).ToUniversalTime().ToString('O')
    resultsDirectory = $trx
    suites = $results
    total = ($results | Measure-Object Total -Sum).Sum
    passed = ($results | Measure-Object Passed -Sum).Sum
    failed = ($results | Measure-Object Failed -Sum).Sum
    skipped = ($results | Measure-Object Skipped -Sum).Sum
}
$summaryPath = Join-Path $trx 'summary.json'
$summary | ConvertTo-Json -Depth 6 | Set-Content $summaryPath -Encoding utf8
Write-Host ("TOTAL {0}: total={1} passed={2} failed={3} skipped={4}" -f $Configuration, $summary.total, $summary.passed, $summary.failed, $summary.skipped)
if ($summary.failed -ne 0) { exit 1 }
Write-Output $summaryPath
