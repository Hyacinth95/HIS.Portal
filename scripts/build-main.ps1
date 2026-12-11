#requires -Version 7.0
param([string]$Dotnet)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
Push-Location $root
try {
    $revision = (& git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read source revision.' }
    if (& git status --porcelain) { throw 'Commit source changes before producing a main-line build manifest.' }
    $tree = (& git rev-parse 'HEAD^{tree}').Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot read source tree.' }

    if (-not $Dotnet) {
        $candidates = @((Get-Command dotnet -ErrorAction SilentlyContinue).Source,
            (Join-Path $env:LOCALAPPDATA 'Microsoft/dotnet/dotnet.exe'))
        foreach ($candidate in $candidates) {
            if (-not $candidate -or -not (Test-Path -LiteralPath $candidate)) { continue }
            $sdkVersion = & $candidate --version 2>$null
            if ($LASTEXITCODE -eq 0 -and $sdkVersion -match '^10\.') { $Dotnet = $candidate; break }
        }
    }
    if (-not $Dotnet -or -not (Test-Path -LiteralPath $Dotnet)) { throw 'A .NET 10 SDK is required; pass -Dotnet <dotnet.exe>.' }
    $Dotnet = (Resolve-Path -LiteralPath $Dotnet).Path
    $sdkVersion = & $Dotnet --version
    if ($LASTEXITCODE -ne 0 -or $sdkVersion -notmatch '^10\.') { throw 'The selected executable must resolve a .NET 10 SDK.' }

    foreach ($vendor in @('Avalonia50b', 'AvaloniaDataGrid50b')) {
        $vendorRoot = Join-Path $root "third_party/$vendor"
        foreach ($line in Get-Content -LiteralPath (Join-Path $vendorRoot 'MANIFEST.sha256')) {
            if ($line -notmatch '^([0-9A-Fa-f]{64})  (.+)$') { throw "Invalid dependency manifest line: $vendor" }
            $expected = $matches[1]; $relative = $matches[2]
            if ((Get-FileHash -LiteralPath (Join-Path $vendorRoot $relative)).Hash -ne $expected) { throw "Dependency hash mismatch: $vendor/$relative" }
        }
    }

    $artifacts = Join-Path $root 'artifacts'
    # Keep this build graph separate from historical output already present in the main worktree.
    $buildArtifacts = Join-Path $artifacts 'main-build-output'
    $buildRoot = Join-Path $artifacts 'main-build'
    $runRoot = Join-Path $buildRoot ([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ'))
    New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
    $env:DOTNET_HOST_PATH = $Dotnet
    $env:DOTNET_ROOT = Split-Path $Dotnet -Parent
    $env:DOTNET_CLI_HOME = Join-Path $artifacts 'dotnet-home'
    $env:NUGET_PACKAGES = Join-Path $root '.packages'
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $artifacts 'nuget-http'
    $env:NUGET_PLUGINS_CACHE_PATH = Join-Path $artifacts 'nuget-plugins'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $steps = [System.Collections.Generic.List[object]]::new()
    function Invoke-BuildStep([string]$Name, [string[]]$Arguments) {
        $log = Join-Path $runRoot "$Name.log"
        & $Dotnet @Arguments *> $log
        $stepExit = $LASTEXITCODE
        $steps.Add([pscustomobject]@{ name = $Name; exitCode = $stepExit; log = $log })
        if ($stepExit -ne 0) { Get-Content -LiteralPath $log -Tail 35; throw "$Name failed ($stepExit); see $log" }
        Write-Host "$Name PASS"
    }
    $properties = @('-p:Platform=x64', "-p:ArtifactsPath=$buildArtifacts")
    Invoke-BuildStep 'restore' (@('restore', 'HIS.Portal.slnx', '--locked-mode', '--disable-parallel', '-p:RuntimeIdentifier=win-x64') + $properties)
    Invoke-BuildStep 'build' (@('build', 'HIS.Portal.slnx', '-c', 'Release', '--no-restore', '-m:1', '--disable-build-servers', '-v', 'minimal') + $properties)
    foreach ($app in @('Host', 'App')) {
        $publish = Join-Path $runRoot $app.ToLowerInvariant()
        Invoke-BuildStep "publish-$app" (@('publish', "src/HIS.Portal.$app/HIS.Portal.$app.csproj", '-c', 'Release', '-r', 'win-x64', '--no-restore', '--self-contained', 'false', '-o', $publish) + $properties)
    }
    if ((& git rev-parse HEAD).Trim() -ne $revision -or (& git status --porcelain)) { throw 'Source changed during the build; no provenance manifest will be published.' }
    $outputs = @(foreach ($app in @('host', 'app')) {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $runRoot $app) -File -Recurse) {
            [pscustomobject]@{ path = [IO.Path]::GetRelativePath($runRoot, $file.FullName).Replace('\', '/'); bytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName).Hash }
        }
    })
    $provenance = [ordered]@{
        schemaVersion = 1; sourceCommit = $revision; sourceTree = $tree; sourceCleanBeforeAndAfter = $true
        sdkVersion = $sdkVersion; generatedUtc = [DateTime]::UtcNow.ToString('o'); runDirectory = $runRoot; buildArtifacts = $buildArtifacts
        scope = 'build-and-publish-only; no GUI launched; no new visual acceptance claimed'
        visualAcceptance = 'Accepted explicitly by the user on 2026-12-11'
        steps = $steps.ToArray(); outputs = $outputs
    }
    $json = $provenance | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText((Join-Path $runRoot 'provenance.json'), $json)
    [IO.File]::WriteAllText((Join-Path $buildRoot 'provenance.json'), $json)
    Write-Host "BUILD PASS: $runRoot"
    Write-Host "PROVENANCE: $(Join-Path $runRoot 'provenance.json')"
}
finally { Pop-Location }
