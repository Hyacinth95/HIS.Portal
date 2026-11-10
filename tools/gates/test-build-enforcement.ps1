param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab'
)

$ErrorActionPreference = 'Stop'
$dotnet = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Microsoft/dotnet/dotnet.exe'
if (-not (Test-Path $dotnet)) { throw "dotnet not found: $dotnet" }

$hostProject = Join-Path $Root 'src\HIS.Portal.Host\HIS.Portal.Host.csproj'
$negativeSource = Join-Path $Root 'src\HIS.Portal.Host\__s0_gate_negative__.cs'
if (Test-Path $negativeSource) { throw "Refusing to overwrite existing negative source: $negativeSource" }
$artifacts = Join-Path $LabRoot 'artifacts'

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$logRoot = Join-Path $LabRoot "build-enforcement-$stamp-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Path $logRoot -Force | Out-Null
$results = @()

# G4 is enforced by the Host build target. A temporary forbidden string must fail the normal
# Host build; the file is removed in finally so production source is left unchanged.
try {
    @'
internal static class S0GateNegative
{
    internal const string Value = "Oracle";
}
'@ | Set-Content -Encoding utf8 $negativeSource

    $buildLog = Join-Path $logRoot 'g4-build-failure.log'
    & $dotnet build $hostProject -c Debug --no-restore -m:1 --disable-build-servers "-p:ArtifactsPath=$artifacts" 2>&1 | Tee-Object -FilePath $buildLog
    $code = $LASTEXITCODE
    if ($code -eq 0) { throw 'Host build unexpectedly accepted a forbidden source string.' }
    if (-not (Select-String -Path $buildLog -Pattern 'ForbiddenBusinessString' -Quiet)) {
        throw "Host build failed with exit $code but did not report ForbiddenBusinessString."
    }
    $results += [pscustomobject]@{ Gate = 'G4'; Entry = 'dotnet build Host'; ExitCode = $code; Token = 'ForbiddenBusinessString' }
    Write-Host "G4 build enforcement: rejected (exit=$code)" -ForegroundColor Green
}
finally {
    if (Test-Path $negativeSource) { Remove-Item $negativeSource -Force }
}

# G5 is enforced by the Host publish target. Pre-seed the publish directory with an M1 assembly;
# publish must leave it in place and G5 must fail the publish command.
$negativePublish = Join-Path $logRoot 'negative-publish'
New-Item -ItemType Directory -Path $negativePublish -Force | Out-Null
New-Item -ItemType File -Path (Join-Path $negativePublish 'HIS.Portal.App.dll') | Out-Null
$publishLog = Join-Path $logRoot 'g5-publish-failure.log'
& $dotnet publish $hostProject -c Release -r win-x64 --self-contained false --no-restore -m:1 --disable-build-servers "-p:ArtifactsPath=$artifacts" -o $negativePublish 2>&1 | Tee-Object -FilePath $publishLog
$publishCode = $LASTEXITCODE
if ($publishCode -eq 0) { throw 'Host publish unexpectedly accepted a forbidden publish file.' }
if (-not (Select-String -Path $publishLog -Pattern 'ForbiddenPublish' -Quiet)) {
    throw "Host publish failed with exit $publishCode but did not report ForbiddenPublish."
}
$results += [pscustomobject]@{ Gate = 'G5'; Entry = 'dotnet publish Host'; ExitCode = $publishCode; Token = 'ForbiddenPublish' }
Write-Host "G5 publish enforcement: rejected (exit=$publishCode)" -ForegroundColor Green

$results | Format-Table Gate, Entry, ExitCode, Token -AutoSize | Out-String | Write-Host
Write-Host "BUILD ENFORCEMENT: PASS (samples=$logRoot)" -ForegroundColor Green
exit 0
