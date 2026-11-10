#requires -Version 7.0
<#
  PLAN-1-A one-command build + stage + run.

  Everything generated goes to D:\HIS.Portal-Plan1-Lab (obj/bin, plugin bundles, stdout/stderr,
  logs, evidence). Nothing binary is written into the F: worktree; the only F: writes are
  experiments/plan-1/results/A.json and the small artifacts copy under experiments/plan-1/A/artifacts.

  Usage:
      pwsh -NoProfile -File .\run.ps1
      pwsh -NoProfile -File .\run.ps1 -Configuration Debug
      pwsh -NoProfile -File .\run.ps1 -SkipBuild      # reuse last build/staging, just re-run the host
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'

$projectRoot = $PSScriptRoot
$plan1Root = Split-Path $projectRoot -Parent
$labRoot = 'D:\HIS.Portal-Plan1-Lab'
$labA = Join-Path $labRoot 'A'
$logsDir = Join-Path $labRoot 'logs'
$artifactsDir = Join-Path $labA 'artifacts'
$pluginsDir = Join-Path $labA 'plugins'
$resultsDir = Join-Path $plan1Root 'results'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logPath = Join-Path $logsDir "A-$stamp.log"
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
$nugetConfig = Join-Path $plan1Root 'NuGet.config'

New-Item -ItemType Directory -Force -Path $logsDir, $artifactsDir, $pluginsDir, $resultsDir, (Join-Path $projectRoot 'artifacts') | Out-Null

$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

function Write-Log {
    param([string]$Message, [string]$Level = 'INFO')
    $line = '[{0}] [{1}] {2}' -f (Get-Date -Format 'HH:mm:ss'), $Level, $Message
    Write-Host $line
    Add-Content -LiteralPath $logPath -Value $line -Encoding utf8
}

function Invoke-DotnetStep {
    param([string[]]$Arguments, [string]$Label)
    Write-Log ('dotnet ' + ($Arguments -join ' ')) 'CMD'
    $output = & $dotnet @Arguments 2>&1
    $code = $LASTEXITCODE
    foreach ($line in $output) {
        Add-Content -LiteralPath $logPath -Value ([string]$line) -Encoding utf8
    }
    if ($code -ne 0) {
        Write-Log "$Label failed with exit code $code" 'ERROR'
        $output | Select-Object -Last 40 | ForEach-Object { Write-Host ([string]$_) }
        throw "$Label failed (exit $code). Full log: $logPath"
    }
    Write-Log "$Label ok"
}

function Get-AssemblyVersionString {
    param([string]$Path)
    try {
        return [System.Reflection.AssemblyName]::GetAssemblyName($Path).Version.ToString()
    }
    catch {
        return '<unreadable: ' + $_.Exception.GetType().Name + '>'
    }
}

if (-not (Test-Path $dotnet)) {
    throw "dotnet not found at $dotnet"
}

Write-Log "PLAN-1-A run $stamp"
Write-Log "project root : $projectRoot"
Write-Log "lab root     : $labRoot"
Write-Log "configuration: $Configuration"
Write-Log "nuget config : $nugetConfig"

$projects = [ordered]@{
    'Plan1.PrivateDep.V1'  = Join-Path $projectRoot 'Plan1.PrivateDep.V1\Plan1.PrivateDep.V1.csproj'
    'Plan1.PrivateDep.V2'  = Join-Path $projectRoot 'Plan1.PrivateDep.V2\Plan1.PrivateDep.V2.csproj'
    'Plan1.A.Contracts'    = Join-Path $projectRoot 'Plan1.A.Contracts\Plan1.A.Contracts.csproj'
    'Plan1.Plugin.Alpha'   = Join-Path $projectRoot 'Plan1.Plugin.Alpha\Plan1.Plugin.Alpha.csproj'
    'Plan1.Plugin.Beta'    = Join-Path $projectRoot 'Plan1.Plugin.Beta\Plan1.Plugin.Beta.csproj'
    'Plan1.A.Host'         = Join-Path $projectRoot 'Plan1.A.Host\Plan1.A.Host.csproj'
}

foreach ($pair in $projects.GetEnumerator()) {
    if (-not (Test-Path $pair.Value)) {
        throw "missing project: $($pair.Value)"
    }
}

if (-not $SkipBuild) {
    # 1) restore every project with the nearest config (experiments/plan-1/NuGet.config)
    foreach ($pair in $projects.GetEnumerator()) {
        Invoke-DotnetStep -Label "restore $($pair.Key)" -Arguments @(
            'restore', $pair.Value,
            '--configfile', $nugetConfig,
            "-p:Configuration=$Configuration",
            '--nologo'
        )
    }

    # 2) private dependencies first: two builds, same simple name, different versions
    Invoke-DotnetStep -Label 'build Plan1.PrivateDep.V1' -Arguments @(
        'build', $projects['Plan1.PrivateDep.V1'], '-c', $Configuration, '--no-restore', '--nologo', '-v', 'minimal'
    )
    Invoke-DotnetStep -Label 'build Plan1.PrivateDep.V2' -Arguments @(
        'build', $projects['Plan1.PrivateDep.V2'], '-c', $Configuration, '--no-restore', '--nologo', '-v', 'minimal'
    )

    # 3) plugins (their <Reference>/HintPath points at the two build outputs above)
    Invoke-DotnetStep -Label 'build Plan1.Plugin.Alpha' -Arguments @(
        'build', $projects['Plan1.Plugin.Alpha'], '-c', $Configuration, '--no-restore', '--nologo', '-v', 'minimal'
    )
    Invoke-DotnetStep -Label 'build Plan1.Plugin.Beta' -Arguments @(
        'build', $projects['Plan1.Plugin.Beta'], '-c', $Configuration, '--no-restore', '--nologo', '-v', 'minimal'
    )

    # 4) host
    Invoke-DotnetStep -Label 'build Plan1.A.Host' -Arguments @(
        'build', $projects['Plan1.A.Host'], '-c', $Configuration, '--no-restore', '--nologo', '-v', 'minimal'
    )
}
else {
    Write-Log 'SkipBuild: reusing existing build output and staged bundles' 'WARN'
}

# 5) stage the two self-contained bundles (each with its OWN Plan1.PrivateDep.dll)
$alphaOut = Join-Path $labRoot "bin\Plan1.Plugin.Alpha\$Configuration\net10.0"
$betaOut = Join-Path $labRoot "bin\Plan1.Plugin.Beta\$Configuration\net10.0"

foreach ($bundle in @('alpha', 'beta')) {
    $target = Join-Path $pluginsDir $bundle
    if (Test-Path $target) {
        Remove-Item -LiteralPath $target -Recurse -Force
        Write-Log "cleared stale bundle $target"
    }
    New-Item -ItemType Directory -Force -Path $target | Out-Null
}

Copy-Item -LiteralPath (Join-Path $alphaOut 'Plan1.Plugin.Alpha.dll') -Destination (Join-Path $pluginsDir 'alpha') -Force
Copy-Item -LiteralPath (Join-Path $alphaOut 'Plan1.Plugin.Alpha.deps.json') -Destination (Join-Path $pluginsDir 'alpha') -Force
Copy-Item -LiteralPath (Join-Path $alphaOut 'Plan1.PrivateDep.dll') -Destination (Join-Path $pluginsDir 'alpha') -Force

Copy-Item -LiteralPath (Join-Path $betaOut 'Plan1.Plugin.Beta.dll') -Destination (Join-Path $pluginsDir 'beta') -Force
Copy-Item -LiteralPath (Join-Path $betaOut 'Plan1.Plugin.Beta.deps.json') -Destination (Join-Path $pluginsDir 'beta') -Force
Copy-Item -LiteralPath (Join-Path $betaOut 'Plan1.PrivateDep.dll') -Destination (Join-Path $pluginsDir 'beta') -Force

$alphaDep = Join-Path $pluginsDir 'alpha\Plan1.PrivateDep.dll'
$betaDep = Join-Path $pluginsDir 'beta\Plan1.PrivateDep.dll'
$alphaDepVersion = Get-AssemblyVersionString $alphaDep
$betaDepVersion = Get-AssemblyVersionString $betaDep

Write-Log "staged alpha bundle: alpha dep version=$alphaDepVersion"
Write-Log "staged beta  bundle: beta  dep version=$betaDepVersion"

if ($alphaDepVersion -ne '1.0.0.0' -or $betaDepVersion -ne '2.0.0.0') {
    throw "staged private dependency versions are wrong (alpha=$alphaDepVersion, beta=$betaDepVersion). The bundles must not share one dependency copy."
}

# 6) run the real desktop host
$hostExe = Join-Path $labRoot "bin\Plan1.A.Host\$Configuration\net10.0\Plan1.A.Host.exe"
if (-not (Test-Path $hostExe)) {
    throw "host executable not found: $hostExe"
}

$evidencePath = Join-Path $artifactsDir 'A-host-evidence.json'
if (Test-Path $evidencePath) {
    Remove-Item -LiteralPath $evidencePath -Force
}

$stdoutPath = Join-Path $artifactsDir "A-host-stdout-$stamp.txt"
$stderrPath = Join-Path $artifactsDir "A-host-stderr-$stamp.txt"

Write-Log "running host: $hostExe"
Write-Log "stdout: $stdoutPath"
Write-Log "stderr: $stderrPath"

$hostArgs = @(
    '--alpha-bundle', (Join-Path $pluginsDir 'alpha'),
    '--beta-bundle', (Join-Path $pluginsDir 'beta'),
    '--out', $evidencePath
)

$process = Start-Process -FilePath $hostExe -ArgumentList $hostArgs -NoNewWindow -Wait -PassThru `
    -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath

$hostExit = $process.ExitCode
if (Test-Path $stdoutPath) {
    foreach ($line in Get-Content -LiteralPath $stdoutPath) {
        Add-Content -LiteralPath $logPath -Value $line -Encoding utf8
        Write-Host $line
    }
}
if (Test-Path $stderrPath) {
    $stderrLines = Get-Content -LiteralPath $stderrPath
    if ($stderrLines) {
        Add-Content -LiteralPath $logPath -Value '--- stderr ---' -Encoding utf8
        foreach ($line in $stderrLines) {
            Add-Content -LiteralPath $logPath -Value $line -Encoding utf8
            Write-Host $line
        }
    }
}

Write-Log "host exit code: $hostExit"

# 7) publish results/A.json (raw host JSON + artifact references)
$resultsPath = Join-Path $resultsDir 'A.json'
$artifactCopy = Join-Path $artifactsDir 'A-host-evidence.json'

if (Test-Path $evidencePath) {
    $raw = Get-Content -LiteralPath $evidencePath -Raw | ConvertFrom-Json
    if ($raw.generatedAt -is [datetime]) {
        $raw.generatedAt = $raw.generatedAt.ToString('O')
    }

    $artifactInfo = [pscustomobject]@{
        hostEvidenceJson = $evidencePath
        transcriptLog     = $logPath
        hostStdout        = $stdoutPath
        hostStderr        = $stderrPath
        pluginsDir        = $pluginsDir
        alphaBundle       = (Join-Path $pluginsDir 'alpha')
        betaBundle        = (Join-Path $pluginsDir 'beta')
        alphaPrivateDep   = $alphaDep
        betaPrivateDep    = $betaDep
        labRoot           = $labRoot
    }
    $raw | Add-Member -NotePropertyName artifacts -NotePropertyValue $artifactInfo -Force
    $raw | Add-Member -NotePropertyName 'transcriptLog' -NotePropertyValue $logPath -Force

    $json = $raw | ConvertTo-Json -Depth 100
    Set-Content -LiteralPath $resultsPath -Value $json -Encoding utf8NoBOM
    Set-Content -LiteralPath $artifactCopy -Value $json -Encoding utf8NoBOM
    Copy-Item -LiteralPath $resultsPath -Destination (Join-Path $projectRoot 'artifacts\A-host-evidence.json') -Force -ErrorAction SilentlyContinue

    Write-Log "results written: $resultsPath"
    Write-Log "raw host evidence: $evidencePath"
    $summary = $raw.summary
    Write-Log ("summary: pass={0} fail={1} blocked={2} exit={3}" -f $summary.pass, $summary.fail, $summary.blocked, $summary.exitCode)
}
else {
    Write-Log 'host produced no evidence file' 'ERROR'
    $fallback = [pscustomobject]@{
        workstream = 'A'
        generatedAt = (Get-Date).ToString('O')
        environment = [pscustomobject]@{
            os = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
            sessionId = (Get-Process -Id $PID).SessionId
            dotnet = (& $dotnet --version)
            avalonia = '12.1.2'
        }
        summary = [pscustomobject]@{ pass = 0; fail = 0; blocked = 1; exitCode = $hostExit }
        checks = @([pscustomobject]@{
            id = 'HOST-RUN'
            title = 'Host did not produce evidence'
            status = 'BLOCKED'
            detail = "Host exited with $hostExit and wrote no $evidencePath. See transcript $logPath."
            evidence = [pscustomobject]@{ hostExit = $hostExit; stdout = $stdoutPath; stderr = $stderrPath }
        })
        limitations = @('Host run failed before producing evidence; no results were fabricated.')
        artifacts = [pscustomobject]@{ transcriptLog = $logPath; hostStdout = $stdoutPath; hostStderr = $stderrPath }
    }
    $fallbackJson = $fallback | ConvertTo-Json -Depth 20
    Set-Content -LiteralPath $resultsPath -Value $fallbackJson -Encoding utf8NoBOM
    if ($hostExit -eq 0) { $hostExit = 4 }
}

Write-Log "transcript: $logPath"
exit $hostExit
