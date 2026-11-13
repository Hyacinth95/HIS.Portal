param(
    [string]$LabRoot = 'F:\HIS.Portal-S5-R1-Lab',
    [string]$Configuration = 'Debug',
    [switch]$SkipBuild,
    [switch]$FaultOnly
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (!(Test-Path $dotnet)) { $dotnet = 'dotnet' }

$e2e = Join-Path $LabRoot 'e2e'
$artifacts = Join-Path $LabRoot 'artifacts'
$results = Join-Path $e2e 'results'
$logs = Join-Path $e2e 'logs'
New-Item -ItemType Directory -Force $e2e, $results, $logs | Out-Null

$env:HIS_PORTAL_S5_E2E_OUT = Join-Path $e2e 'packages'
$env:HIS_PORTAL_S3_LAB = Join-Path $e2e 's3lab'
$env:HIS_PORTAL_S3_ROOT = $repo
$env:HIS_PORTAL_S5_FAULT_HOOK = '1'
New-Item -ItemType Directory -Force $env:HIS_PORTAL_S5_E2E_OUT | Out-Null

if (!$SkipBuild) {
    & $dotnet build (Join-Path $repo 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj') -c $Configuration -p:Platform=x64 -p:S5TestHooks=true -p:ArtifactsPath="$artifacts" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Runtime test build failed' }
    & $dotnet build (Join-Path $repo 'src\HIS.Portal.Host\HIS.Portal.Host.csproj') -c $Configuration -p:Platform=x64 -p:S5TestHooks=true -p:ArtifactsPath="$artifacts" --nologo -v:q
    if ($LASTEXITCODE -ne 0) { throw 'Host build failed' }
}

# Export the signed neutral v1/v2 packages from the same lab PKI used by the tests.
& $dotnet test (Join-Path $repo 'tests\HIS.Portal.Tests.Runtime\HIS.Portal.Tests.Runtime.csproj') -c $Configuration -p:Platform=x64 -p:ArtifactsPath="$artifacts" --no-build --nologo --filter 'FullyQualifiedName~S5_E2E_FixtureExportTests' -v:q
if ($LASTEXITCODE -ne 0) { throw 'fixture export failed' }

$packages = $env:HIS_PORTAL_S5_E2E_OUT
$v1 = Join-Path $packages 'sample.neutral.1.0.0.nupkg'
$v2 = Join-Path $packages 'sample.neutral.2.0.0.nupkg'
$trust = (Get-Content (Join-Path $packages 'trust-directory.txt') -Raw).Trim()
$hostExe = Get-ChildItem (Join-Path $artifacts "bin\HIS.Portal.Host\$($Configuration.ToLowerInvariant())") -Filter 'HIS.Portal.Host.exe' -Recurse | Select-Object -First 1 -ExpandProperty FullName
if (!(Test-Path $hostExe)) { throw "Host executable not found under $artifacts" }

$policyPath = Join-Path $e2e 'policy.json'
@'
{
  "schemaVersion": 1,
  "sequence": 1,
  "generatedAt": "2026-11-12T00:00:00Z",
  "policyId": "s5-neutral-nonproduction",
  "installation": {
    "allow": [ { "pluginId": "sample.neutral", "versionRange": "[0.0.0,999.0.0)" } ],
    "allowDowngrade": false
  },
  "routeRequirements": [
    { "pluginId": "sample.neutral", "routeId": "main", "permissions": [ "sample.neutral.open" ], "jobTitles": [ "neutral.tester" ] }
  ],
  "capabilities": { "sample.neutral": [ "notifications.publish", "events.publish" ] },
  "capabilityPermissions": {}
}
'@ | Set-Content -Path $policyPath -Encoding utf8

function Write-Scenario([string]$name, [hashtable]$scenario) {
    $scenario.outputPath = Join-Path $results ($name + '.json')
    $path = Join-Path $e2e ($name + '.scenario.json')
    ($scenario | ConvertTo-Json -Depth 8) | Set-Content -Path $path -Encoding utf8
    return $path
}

function Invoke-HostScenario([string]$name, [hashtable]$scenario, [hashtable]$environment = @{}, [int]$expectedExit = 0, [string]$storeKey = '') {
    $storageKey = if ($storeKey) { $storeKey } else { $name }
    $store = Join-Path $e2e ("store-" + $storageKey)
    $diag = Join-Path $logs ("diag-" + $name)
    New-Item -ItemType Directory -Force $store, $diag | Out-Null
    $path = Write-Scenario $name $scenario
    $old = @{}
    foreach ($key in $environment.Keys) { $old[$key] = [Environment]::GetEnvironmentVariable($key, 'Process'); [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process') }
    try {
        $stdout = Join-Path $logs ($name + '.stdout.log')
        $stderr = Join-Path $logs ($name + '.stderr.log')
        $args = @(
            '--nonproduction-lab',
            '--store-root', $store,
            '--diagnostics-dir', $diag,
            '--trust-dir', $trust,
            '--policy-file', $policyPath,
            '--enable-plugin-updates',
            '--s5-scenario', $path
        )
        $process = Start-Process -FilePath $hostExe -ArgumentList $args -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        $process.WaitForExit(180000) | Out-Null
        if (!$process.HasExited) { $process.Kill(); throw "scenario $name timed out" }
        $exit = $process.ExitCode
        if ($exit -ne $expectedExit) {
            throw "scenario $name exited $exit (expected $expectedExit); see $stdout / $stderr"
        }
        $resultPath = Join-Path $results ($name + '.json')
        if (!(Test-Path $resultPath)) { throw "scenario $name produced no result JSON" }
        $result = Get-Content $resultPath -Raw | ConvertFrom-Json
        if (!$result.ok) { throw "scenario $name result is not ok; see $resultPath" }
        return $result
    }
    finally {
        foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
    }
}

function Invoke-HostKill([string]$name, [hashtable]$scenario, [hashtable]$environment, [string]$marker, [int]$timeoutSeconds = 120, [string]$storeKey = '') {
    $storageKey = if ($storeKey) { $storeKey } else { $name }
    $store = Join-Path $e2e ("store-" + $storageKey)
    $diag = Join-Path $logs ("diag-" + $name)
    New-Item -ItemType Directory -Force $store, $diag | Out-Null
    $scenario.markerPath = $marker
    $path = Write-Scenario $name $scenario
    $old = @{}
    foreach ($key in $environment.Keys) { $old[$key] = [Environment]::GetEnvironmentVariable($key, 'Process'); [Environment]::SetEnvironmentVariable($key, $environment[$key], 'Process') }
    try {
        if (Test-Path $marker) { Remove-Item $marker -Force }
        $stdout = Join-Path $logs ($name + '.stdout.log')
        $stderr = Join-Path $logs ($name + '.stderr.log')
        $args = @(
            '--nonproduction-lab',
            '--store-root', $store,
            '--diagnostics-dir', $diag,
            '--trust-dir', $trust,
            '--policy-file', $policyPath,
            '--enable-plugin-updates',
            '--s5-scenario', $path
        )
        $process = Start-Process -FilePath $hostExe -ArgumentList $args -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
        $deadline = (Get-Date).AddSeconds($timeoutSeconds)
        while (!(Test-Path $marker)) {
            if ($process.HasExited) { throw "kill scenario $name exited before the fault marker (exit $($process.ExitCode))" }
            if ((Get-Date) -gt $deadline) { $process.Kill(); throw "kill scenario $name did not reach the fault marker" }
            Start-Sleep -Milliseconds 100
        }
        Stop-Process -Id $process.Id -Force
        $process.WaitForExit(10000) | Out-Null
        Set-Content -Path (Join-Path $results ($name + '.killed.txt')) -Value ("pid={0}; marker={1}; at={2:O}" -f $process.Id, $marker, (Get-Date))
    }
    finally {
        foreach ($key in $environment.Keys) { [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process') }
    }
}

$base = @{
    pluginId = 'sample.neutral'
    routeId = 'main'
    instanceKey = 'default'
    version = '1.0.0'
}

if (!$FaultOnly) {

# 1. First install, real navigation and screenshot.
$first = $base.Clone()
$first.action = 'install'
$first.packagePath = $v1
$first.login = $true
$first.navigate = $true
$first.expectedNavigation = 'Opened'
$first.expectedServiceReady = $true
$first.expectedGeneration = 1
$first.expectedCommittedVersion = '1.0.0'
$first.expectedStartPhase = 'Started'
$first.expectedRoutePublication = 'Published'
$first.expectUpdateSuccess = $true
$first.screenshotPath = Join-Path $e2e 'first-install.png'
Invoke-HostScenario 'first-install' $first | Out-Null

# 2. v1 -> v2 update with the old instance started by recovery first.
$update = $base.Clone()
$update.action = 'update'
$update.version = '2.0.0'
$update.packagePath = $v2
$update.login = $true
$update.recoverFirst = $true
$update.navigate = $true
$update.expectedNavigation = 'Opened'
$update.expectedServiceReady = $true
$update.expectedGeneration = 2
$update.expectedCommittedVersion = '2.0.0'
$update.expectedStartPhase = 'Started'
$update.expectedRoutePublication = 'Published'
$update.expectUpdateSuccess = $true
$update.screenshotPath = Join-Path $e2e 'update-v2.png'
Invoke-HostScenario 'update-v2' $update -StoreKey 'first-install' | Out-Null

# 3. Committed T10 while no session: AwaitingSession, no T10b.
$wait = $base.Clone()
$wait.action = 'install'
$wait.packagePath = $v1
$wait.login = $false
$wait.navigate = $false
$wait.expectedServiceReady = $false
$wait.expectedGeneration = 1
$wait.expectedCommittedVersion = '1.0.0'
$wait.expectedStartPhase = 'AwaitingSession'
$wait.expectedRoutePublication = 'None'
$wait.expectedAwaitingSession = $true
$wait.expectUpdateSuccess = $true
Invoke-HostScenario 'session-wait' $wait | Out-Null

# 4. Login resumes the same transaction with a new instance and publishes.
$resume = $base.Clone()
$resume.action = 'recover'
$resume.login = $true
$resume.navigate = $true
$resume.expectedNavigation = 'Opened'
$resume.expectedServiceReady = $true
$resume.expectedGeneration = 1
$resume.expectedCommittedVersion = '1.0.0'
$resume.expectedStartPhase = 'Started'
$resume.expectedRoutePublication = 'Published'
Invoke-HostScenario 'session-resume' $resume -StoreKey 'session-wait' | Out-Null

# 5. Dirty page makes the update Busy; the old v1 state must be restored and still serve.
$busySeed = $base.Clone()
$busySeed.action = 'install'
$busySeed.packagePath = $v1
$busySeed.login = $true
$busySeed.navigate = $true
$busySeed.expectedNavigation = 'Opened'
$busySeed.expectedServiceReady = $true
$busySeed.expectedGeneration = 1
$busySeed.expectedCommittedVersion = '1.0.0'
$busySeed.expectUpdateSuccess = $true
Invoke-HostScenario 'busy-seed' $busySeed @{ HIS_PORTAL_FIXTURE_START_DIRTY = '1' } | Out-Null

$busy = $base.Clone()
$busy.action = 'update'
$busy.version = '2.0.0'
$busy.packagePath = $v2
$busy.login = $true
$busy.recoverFirst = $true
$busy.openBeforeUpdate = $true
$busy.navigate = $true
$busy.navigateAfter = $true
$busy.expectedNavigation = 'Activated'
$busy.expectedServiceReady = $true
$busy.expectedGeneration = 1
$busy.expectedCommittedVersion = '1.0.0'
$busy.expectedStartPhase = 'Started'
$busy.expectedRoutePublication = 'Published'
$busy.expectUpdateSuccess = $false
Invoke-HostScenario 'busy-dirty' $busy @{ HIS_PORTAL_FIXTURE_START_DIRTY = '1' } -StoreKey 'busy-seed' | Out-Null

# 6. Formal v2 start failure rolls back to v1 through T10b/T12 and navigates v1.
$seedFail = $base.Clone()
$seedFail.action = 'install'
$seedFail.packagePath = $v1
$seedFail.login = $true
$seedFail.navigate = $true
$seedFail.expectedNavigation = 'Opened'
$seedFail.expectedServiceReady = $true
$seedFail.expectedGeneration = 1
$seedFail.expectedCommittedVersion = '1.0.0'
$seedFail.expectUpdateSuccess = $true
Invoke-HostScenario 'formal-fail-seed' $seedFail | Out-Null

$fail = $base.Clone()
$fail.action = 'update'
$fail.version = '2.0.0'
$fail.packagePath = $v2
$fail.login = $true
$fail.recoverFirst = $true
$fail.navigate = $true
$fail.expectedNavigation = 'Opened'
$fail.expectedServiceReady = $true
$fail.expectedGeneration = 3
$fail.expectedCommittedVersion = '1.0.0'
$fail.expectedStartPhase = 'Started'
$fail.expectedRoutePublication = 'Published'
$fail.expectUpdateSuccess = $true
Invoke-HostScenario 'formal-fail' $fail @{ HIS_PORTAL_FIXTURE_FAIL_START_VERSION = '2.0.0' } -StoreKey 'formal-fail-seed' | Out-Null

# 7. First install formal start failure: no previous good, disabled and no route.
$firstFail = $base.Clone()
$firstFail.action = 'install'
$firstFail.packagePath = $v1
$firstFail.login = $true
$firstFail.navigate = $false
$firstFail.expectedServiceReady = $false
$firstFail.expectedGeneration = 2
$firstFail.expectedRoutePublication = 'Failed'
$firstFail.expectedDisabled = $true
$firstFail.expectUpdateSuccess = $false
$firstFail.outputPath = $null
Invoke-HostScenario 'first-install-fail' $firstFail @{ HIS_PORTAL_FIXTURE_FAIL_START_VERSION = '1.0.0' } | Out-Null

# 8. Kill after T10, restart recovery completes T10a and navigates v2.
$killSeed = $base.Clone()
$killSeed.action = 'install'
$killSeed.packagePath = $v1
$killSeed.login = $true
$killSeed.navigate = $true
$killSeed.expectedNavigation = 'Opened'
$killSeed.expectedServiceReady = $true
$killSeed.expectedGeneration = 1
$killSeed.expectedCommittedVersion = '1.0.0'
$killSeed.expectUpdateSuccess = $true
Invoke-HostScenario 'kill-seed' $killSeed | Out-Null

$killT10 = $base.Clone()
$killT10.action = 'update'
$killT10.version = '2.0.0'
$killT10.packagePath = $v2
$killT10.login = $true
$killT10.recoverFirst = $true
$killT10.navigate = $false
$killT10.fault = 'after-t10'
$markerT10 = Join-Path $results 'after-t10.marker'
Invoke-HostKill 'kill-after-t10' $killT10 @{} $markerT10 -StoreKey 'kill-seed'

$recoverT10 = $base.Clone()
$recoverT10.action = 'recover'
$recoverT10.login = $true
$recoverT10.navigate = $true
$recoverT10.expectedNavigation = 'Opened'
$recoverT10.expectedServiceReady = $true
$recoverT10.expectedGeneration = 2
$recoverT10.expectedCommittedVersion = '2.0.0'
$recoverT10.expectedStartPhase = 'Started'
$recoverT10.expectedRoutePublication = 'Published'
Invoke-HostScenario 'recover-after-t10' $recoverT10 -StoreKey 'kill-seed' | Out-Null

# 9. Kill after P4 (Published, gate not swapped), restart recovery re-establishes P5.
$killSeed2 = $base.Clone()
$killSeed2.action = 'install'
$killSeed2.packagePath = $v1
$killSeed2.login = $true
$killSeed2.navigate = $false
$killSeed2.expectedServiceReady = $true
$killSeed2.expectedGeneration = 1
$killSeed2.expectedCommittedVersion = '1.0.0'
$killSeed2.expectUpdateSuccess = $true
Invoke-HostScenario 'kill-seed2' $killSeed2 | Out-Null

$killP4 = $base.Clone()
$killP4.action = 'update'
$killP4.version = '2.0.0'
$killP4.packagePath = $v2
$killP4.login = $true
$killP4.recoverFirst = $true
$killP4.navigate = $false
$killP4.fault = 'after-p4'
$markerP4 = Join-Path $results 'after-p4.marker'
Invoke-HostKill 'kill-after-p4' $killP4 @{} $markerP4 -StoreKey 'kill-seed2'

$recoverP4 = $base.Clone()
$recoverP4.action = 'recover'
$recoverP4.login = $true
$recoverP4.navigate = $true
$recoverP4.expectedNavigation = 'Opened'
$recoverP4.expectedServiceReady = $true
$recoverP4.expectedGeneration = 2
$recoverP4.expectedCommittedVersion = '2.0.0'
$recoverP4.expectedStartPhase = 'Started'
$recoverP4.expectedRoutePublication = 'Published'
Invoke-HostScenario 'recover-after-p4' $recoverP4 -StoreKey 'kill-seed2' | Out-Null

}

if ($FaultOnly) {
    foreach ($point in 'after-p1','before-p5','after-p5') {
        $key = 'r7-' + $point
        $seed = $base.Clone()
        $seed.action = 'install'
        $seed.packagePath = $v1
        $seed.login = $true
        $seed.navigate = $true
        $seed.expectedNavigation = 'Opened'
        $seed.expectedServiceReady = $true
        $seed.expectedGeneration = 1
        $seed.expectedCommittedVersion = '1.0.0'
        $seed.expectedStartPhase = 'Started'
        $seed.expectedRoutePublication = 'Published'
        $seed.expectUpdateSuccess = $true
        Invoke-HostScenario ('r7-seed-' + $point) $seed -StoreKey $key | Out-Null

        $kill = $base.Clone()
        $kill.action = 'update'
        $kill.version = '2.0.0'
        $kill.packagePath = $v2
        $kill.login = $true
        $kill.recoverFirst = $true
        $kill.navigate = $false
        $kill.fault = $point
        $marker = Join-Path $results ($point + '.marker')
        Invoke-HostKill ('r7-kill-' + $point) $kill @{} $marker -StoreKey $key

        $pre = $base.Clone()
        $pre.action = 'verify'
        $pre.login = $true
        $pre.navigate = $true
        Invoke-HostScenario ('r7-postkill-' + $point) $pre -StoreKey $key | Out-Null

        $recover = $base.Clone()
        $recover.action = 'recover'
        $recover.login = $true
        $recover.navigate = $true
        Invoke-HostScenario ('r7-recover-' + $point) $recover -StoreKey $key | Out-Null
    }

    $key = 'r7-up120'
    $seed = $base.Clone()
    $seed.action = 'install'
    $seed.packagePath = $v1
    $seed.login = $true
    $seed.navigate = $true
    $seed.expectedNavigation = 'Opened'
    $seed.expectedCommittedVersion = '1.0.0'
    $seed.expectUpdateSuccess = $true
    Invoke-HostScenario 'r7-up120-seed' $seed -StoreKey $key | Out-Null

    $up = $base.Clone()
    $up.action = 'update'
    $up.version = '2.0.0'
    $up.packagePath = $v2
    $up.login = $true
    $up.recoverFirst = $true
    $up.navigate = $false
    $up.fault = 'after-t10b-failed'
    $up.failT10b = $true
    $up.failPrepare = $true
    $marker = Join-Path $results 'after-t10b-failed.marker'
    Invoke-HostKill 'r7-up120-kill' $up @{} $marker -StoreKey $key

    $pre = $base.Clone()
    $pre.action = 'verify'
    $pre.login = $true
    $pre.navigate = $true
    Invoke-HostScenario 'r7-up120-postkill' $pre -StoreKey $key | Out-Null

    $recover = $base.Clone()
    $recover.action = 'recover'
    $recover.login = $true
    $recover.navigate = $true
    Invoke-HostScenario 'r7-up120-recover' $recover -StoreKey $key | Out-Null

    $key = 'r7-b3'
    $seed = $base.Clone()
    $seed.action = 'install'
    $seed.packagePath = $v1
    $seed.login = $true
    $seed.navigate = $true
    $seed.expectedNavigation = 'Opened'
    $seed.expectedCommittedVersion = '1.0.0'
    $seed.expectUpdateSuccess = $true
    Invoke-HostScenario 'r7-b3-seed' $seed -StoreKey $key | Out-Null

    $store = Join-Path $e2e ('store-' + $key)
    $durableMarker = Join-Path $results 'r7-b3-durable.marker'
    $lockedMarker = Join-Path $results 'r7-b3-locked.marker'
    Remove-Item $durableMarker, $lockedMarker -Force -ErrorAction SilentlyContinue
    $lockHelper = Start-Process -FilePath 'pwsh' -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'Bypass',
        '-File', (Join-Path $PSScriptRoot 'hold-store-lock.ps1'),
        '-LockPath', (Join-Path $store 'store.lock'),
        '-DurableMarker', $durableMarker,
        '-LockedMarker', $lockedMarker,
        '-HoldSeconds', '20'
    ) -PassThru -NoNewWindow

    $b3 = $base.Clone()
    $b3.action = 'update'
    $b3.version = '2.0.0'
    $b3.packagePath = $v2
    $b3.login = $true
    $b3.recoverFirst = $true
    $b3.navigate = $false
    $b3.durableMarker = $durableMarker
    $b3.lockReadyMarker = $lockedMarker
    $b3.expectUpdateSuccess = $false
    Invoke-HostScenario 'r7-b3-durable-reacquire-fail' $b3 -StoreKey $key | Out-Null
    $lockHelper.WaitForExit(30000) | Out-Null

    $pre = $base.Clone()
    $pre.action = 'verify'
    $pre.login = $true
    $pre.navigate = $true
    Invoke-HostScenario 'r7-b3-post' $pre -StoreKey $key | Out-Null

    $recover = $base.Clone()
    $recover.action = 'recover'
    $recover.login = $true
    $recover.navigate = $true
    Invoke-HostScenario 'r7-b3-recover' $recover -StoreKey $key | Out-Null
}

$summary = [ordered]@{
    schemaVersion = 1
    at = (Get-Date).ToUniversalTime().ToString('O')
    labRoot = $e2e
    hostExecutable = $hostExe
    trustDirectory = $trust
    policyFile = $policyPath
    scenarios = (Get-ChildItem $results -Filter '*.json' | Select-Object -ExpandProperty Name)
    killed = (Get-ChildItem $results -Filter '*.killed.txt' | Select-Object -ExpandProperty Name)
    screenshots = (Get-ChildItem $e2e -Filter '*.png' | Select-Object -ExpandProperty Name)
}
$summary | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $e2e 'summary.json') -Encoding utf8
Write-Output ('S5 E2E complete: ' + (Join-Path $e2e 'summary.json'))
