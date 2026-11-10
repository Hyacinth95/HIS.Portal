#requires -Version 7.0
<#
.SYNOPSIS
  Isolated S1 verification: restore, build, test, run the signature vectors and exercise the
  PackageTool command-line entry points. Every artifact stays under a unique lab directory.

.DESCRIPTION
  - Uses the user-level .NET 10 SDK (Windows x64).
  - Uses a dedicated NuGet config and package cache under the lab; the official nuget.org source is
    the same one the repository's NuGet.config declares, and the read-only F:\nuget archive is only
    a fallback input.
  - Passes an independent ArtifactsPath so this run never writes into another session's output.
  - Writes a summary.json plus raw logs/TRX/vector JSON, and exits non-zero if any step fails.
  - Never writes to the repository worktree, never registers projects in HIS.Portal.slnx, never
    touches an OS certificate store or a production trust directory.

.PARAMETER Root
  Repository root (defaults to this verification checkout).

.PARAMETER LabRoot
  Isolation root. A unique "run-<id>" directory is created inside it.

.PARAMETER RunId
  Optional run id. Required to be unique; a timestamp plus random suffix is used by default.

.EXAMPLE
  pwsh -NoProfile -File tests/HIS.Portal.Tests.Packaging/run-s1-verification.ps1
#>
param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'F:\HIS.Portal-S1-S2-Lab\S1',
    [string]$RunId = '',
    [string]$Configuration = 'Debug',
    [string]$Dotnet = ''
)

$ErrorActionPreference = 'Stop'

if (-not $Dotnet) {
    $Dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
}
if (-not (Test-Path $Dotnet)) {
    throw "dotnet 10 not found at '$Dotnet'."
}
if (-not (Test-Path (Join-Path $Root 'HIS.Portal.slnx'))) {
    throw "repository root '$Root' does not look like HIS.Portal."
}

$randomSuffix = -join (1..6 | ForEach-Object { '0123456789abcdef'[(Get-Random -Maximum 16)] })
if ([string]::IsNullOrWhiteSpace($RunId)) {
    $RunId = '{0}-{1}' -f (Get-Date -Format 'yyyyMMdd-HHmmss'), $randomSuffix
}

$run = Join-Path $LabRoot "run-$RunId"
if (Test-Path $run) {
    throw "run directory '$run' already exists; pick another -RunId."
}

$nugetDirectory = Join-Path $run 'nuget'
$packageCache = Join-Path $nugetDirectory 'packages'
$artifacts = Join-Path $run 'artifacts'
$logs = Join-Path $run 'logs'
$testLab = Join-Path $run 'test-lab'
$vectorsDirectory = Join-Path $run 'vectors'
$trxDirectory = Join-Path $run 'trx'
$cliDirectory = Join-Path $run 'cli'
foreach ($directory in @($run, $nugetDirectory, $packageCache, $logs, $testLab, $vectorsDirectory, $trxDirectory, $cliDirectory)) {
    New-Item -ItemType Directory -Force -Path $directory | Out-Null
}

$nugetConfig = Join-Path $nugetDirectory 'NuGet.config'
@"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
  </packageSources>
  <config>
    <add key="globalPackagesFolder" value="$($packageCache -replace '\\','/')" />
  </config>
  <fallbackPackageFolders>
    <clear />
    <add key="local-readonly-archive" value="F:\nuget\.nuget\packages" />
  </fallbackPackageFolders>
</configuration>
"@ | Set-Content -Path $nugetConfig -Encoding UTF8

$testProject = Join-Path $Root 'tests\HIS.Portal.Tests.Packaging\HIS.Portal.Tests.Packaging.csproj'
$toolProject = Join-Path $Root 'tools\HIS.Portal.PackageTool\HIS.Portal.PackageTool.csproj'
$artifactsArgument = "-p:ArtifactsPath=$artifacts"
$platformArgument = '-p:Platform=x64'
$configurationArgument = @('--configuration', $Configuration)

$env:HIS_PORTAL_S1_LAB = $testLab
$env:DOTNET_CLI_UI_LANGUAGE = 'en'

$steps = [System.Collections.Generic.List[object]]::new()

function Invoke-Step {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action,
        [int[]]$ExpectedExitCodes = @(0)
    )

    $logPath = Join-Path $logs ("{0}.log" -f $Name)
    $global:LASTEXITCODE = 0
    $output = & $Action 2>&1
    $exitCode = $LASTEXITCODE
    $output | Tee-Object -FilePath $logPath | Out-Host

    $expected = $ExpectedExitCodes -contains $exitCode
    $step = [pscustomobject]@{
        step          = $Name
        exitCode      = $exitCode
        expected      = ($ExpectedExitCodes -join ',')
        pass          = $expected
        log           = $logPath
    }
    $steps.Add($step)
    if (-not $expected) {
        throw "step '$Name' exited with $exitCode (expected $($ExpectedExitCodes -join ',')), see $logPath"
    }
}

Write-Host "S1 verification run: $run"
Write-Host "dotnet: $Dotnet"
Write-Host "nuget config: $nugetConfig"

Invoke-Step -Name 'restore' -Action {
    & $Dotnet restore $testProject --configfile $nugetConfig -p:RestorePackagesPath=$packageCache $artifactsArgument
}

Invoke-Step -Name 'build' -Action {
    & $Dotnet build $testProject --no-restore @configurationArgument $platformArgument $artifactsArgument -v:m
}

$trxFileName = 's1-packaging.trx'
$trxPath = Join-Path $trxDirectory $trxFileName
Invoke-Step -Name 'test' -Action {
    & $Dotnet test $testProject --no-build --no-restore @configurationArgument $platformArgument $artifactsArgument `
        --nologo --logger "trx;LogFileName=$trxFileName" --logger 'console;verbosity=normal' --results-directory $trxDirectory
}

$toolDll = Get-ChildItem -Path $artifacts -Filter 'HIS.Portal.PackageTool.dll' -Recurse -ErrorAction SilentlyContinue |
    Select-Object -First 1 -ExpandProperty FullName
if (-not $toolDll) {
    throw "the built PackageTool assembly was not found under $artifacts."
}

Invoke-Step -Name 'vectors' -Action {
    & $Dotnet $toolDll vectors --out $vectorsDirectory --json (Join-Path $vectorsDirectory 'vectors-results.json')
}

# CLI entry points: each command is exercised directly, including an expected rejection.
$pkiDirectory = Join-Path $cliDirectory 'pki'
Invoke-Step -Name 'cli-gen-pki' -Action {
    & $Dotnet $toolDll gen-pki --out $pkiDirectory
}

$manifestPath = Join-Path $cliDirectory 'manifest.json'
$manifestJson = @'
{
  "schemaVersion": 1,
  "id": "sample.neutral",
  "version": "1.0.0",
  "displayName": "Neutral Test Plugin",
  "entry": { "assembly": "lib/net10.0/Sample.Neutral.dll", "type": "Sample.Neutral.NeutralPlugin" },
  "sdk": { "apiVersion": "1.0", "minHostVersion": "0.1.0", "maxHostVersion": "0.2.0" },
  "runtime": { "framework": "net10.0", "rid": "win-x64" },
  "routes": [ { "id": "main", "title": "Neutral Test", "instance": "singleton", "requestedPermission": "sample.neutral.open" } ],
  "capabilities": ["notifications.publish", "events.publish"],
  "dependencies": []
}
'@
$manifestJson | Set-Content -Path $manifestPath -Encoding UTF8
$payloadPath = Join-Path $cliDirectory 'payload.bin'
[System.IO.File]::WriteAllBytes($payloadPath, [System.Text.Encoding]::UTF8.GetBytes('S1 NEUTRAL TEST PAYLOAD (not a real assembly)'))
$unsignedPath = Join-Path $cliDirectory 'unsigned.nupkg'
$signedPath = Join-Path $cliDirectory 'signed.nupkg'
$store = Join-Path $cliDirectory 'store'

Invoke-Step -Name 'cli-pack' -Action {
    & $Dotnet $toolDll pack --manifest $manifestPath --payload $payloadPath --out $unsignedPath
}

Invoke-Step -Name 'cli-sign' -Action {
    & $Dotnet $toolDll sign --in $unsignedPath --out $signedPath --pfx (Join-Path $pkiDirectory 'allowed.pfx') `
        --password 'S1Test!234' --issuer-cer (Join-Path $pkiDirectory 'root.cer')
}

$verificationTime = (Get-Content (Join-Path $pkiDirectory 'trust.json') -Raw | ConvertFrom-Json).generatedAt
Invoke-Step -Name 'cli-verify-signed' -ExpectedExitCodes @(0) -Action {
    & $Dotnet $toolDll verify --package $signedPath --pki $pkiDirectory --time $verificationTime --allow sample.neutral `
        --json (Join-Path $cliDirectory 'verify-signed.json')
}

Invoke-Step -Name 'cli-verify-unsigned' -ExpectedExitCodes @(1) -Action {
    & $Dotnet $toolDll verify --package $unsignedPath --pki $pkiDirectory --time $verificationTime --allow sample.neutral `
        --json (Join-Path $cliDirectory 'verify-unsigned.json')
}

Invoke-Step -Name 'cli-import' -Action {
    & $Dotnet $toolDll import --package $signedPath --pki $pkiDirectory --store $store --allow sample.neutral --txn (Resolve-Path $run | Split-Path -Leaf)
}

# Summarize the xunit TRX and the vector JSON.
$testTotal = 0
$testPassed = 0
$testFailed = 0
$perClass = @()
if (Test-Path $trxPath) {
    [xml]$trx = Get-Content -Path $trxPath -Raw
    $counters = $trx.TestRun.ResultSummary.Counters
    $testTotal = [int]$counters.total
    $testPassed = [int]$counters.passed
    $testFailed = [int]$counters.failed
    $perClass = $trx.TestRun.Results.UnitTestResult |
        Group-Object { ($_.testName -split '\.')[-2] } |
        ForEach-Object {
            [pscustomobject]@{
                testClass = $_.Name
                total     = $_.Count
                failed    = @($_.Group | Where-Object { $_.outcome -ne 'Passed' }).Count
            }
        } |
        Sort-Object testClass
}

$vectorSummary = $null
$vectorsJson = Join-Path $vectorsDirectory 'vectors-results.json'
if (Test-Path $vectorsJson) {
    $vectorSummary = (Get-Content $vectorsJson -Raw | ConvertFrom-Json).summary
}

$gitHead = ''
$gitStatus = ''
try {
    $gitHead = (& git -C $Root rev-parse HEAD 2>$null).Trim()
    $gitStatus = (& git -C $Root status --porcelain 2>$null | Measure-Object).Count
}
catch {
    $gitHead = 'unavailable'
}

$failedSteps = @($steps | Where-Object { -not $_.pass })
$summary = [pscustomobject]@{
    suite          = 'HIS.Portal S1 plugin SDK, package signing and safe import'
    generatedAt    = (Get-Date).ToString('O')
    runId          = $RunId
    runDirectory   = $run
    repositoryRoot = $Root
    gitHead        = $gitHead
    untrackedOrModifiedEntries = $gitStatus
    dotnet         = (& $Dotnet --version)
    environment    = @{
        os      = [System.Environment]::OSVersion.VersionString
        process = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
        labRoot = $LabRoot
    }
    isolation      = @{
        nugetConfig     = $nugetConfig
        packageCache    = $packageCache
        artifactsPath   = $artifacts
        testLab         = $testLab
        vectors         = $vectorsDirectory
        logs            = $logs
        trx             = $trxPath
        cliWorkspace    = $cliDirectory
    }
    tests          = @{
        total     = $testTotal
        passed    = $testPassed
        failed    = $testFailed
        perClass  = $perClass
    }
    vectors        = $vectorSummary
    steps          = $steps
    result         = if ($failedSteps.Count -eq 0 -and $testFailed -eq 0) { 'PASS' } else { 'FAIL' }
    limitations    = @(
        'Engineering acceptance of S1 code only; not FG-4/RG-4 or production approval.',
        'Temporary test PKI generated under the isolation lab; no OS trust store write.',
        'Expiry/staleness/rollback vectors use an injected clock; no RFC3161 timestamp.',
        'Safe extraction/import tests use temporary NTFS directories, not a production store.',
        'These tests do not start the S0 host shell and do not register in HIS.Portal.slnx.'
    )
}

$summaryPath = Join-Path $run 'summary.json'
$summary | ConvertTo-Json -Depth 8 | Set-Content -Path $summaryPath -Encoding UTF8
Write-Host ''
Write-Host ("SUMMARY tests={0} passed={1} failed={2} vectors={3}/{4} result={5}" -f `
    $testTotal, $testPassed, $testFailed, `
    ($(if ($vectorSummary) { $vectorSummary.pass } else { 0 })), `
    ($(if ($vectorSummary) { $vectorSummary.total } else { 0 })), `
    $summary.result)
Write-Host "SUMMARY_JSON $summaryPath"

if ($summary.result -ne 'PASS') {
    exit 1
}

exit 0
