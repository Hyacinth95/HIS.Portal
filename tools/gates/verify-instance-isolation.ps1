param(
    [string]$Root = 'F:\Project\.vueTest\his-vue-nestjs\AvaClient\HIS.Portal',
    [string]$LabRoot = 'D:\HIS.Portal-S0-Lab',
    [string]$Publish = ''
)

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($Publish)) { $Publish = Join-Path $LabRoot 'review-r1\publish\host' }
$exe = Join-Path $Publish 'HIS.Portal.Host.exe'
if (-not (Test-Path $exe)) { throw "Host executable not found: $exe" }

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$sampleRoot = Join-Path $LabRoot "instance-isolation-$stamp-$([guid]::NewGuid().ToString('N').Substring(0,8))"
New-Item -ItemType Directory -Path $sampleRoot -Force | Out-Null
$results = @()

function Add-Result([string]$case, [int]$exitCode, [string]$detail) {
    $script:results += [pscustomobject]@{ Case = $case; ExitCode = $exitCode; Detail = $detail }
    Write-Host "${case}: exit=$exitCode $detail" -ForegroundColor Green
}

function Invoke-Host([string[]]$arguments, [string]$case) {
    $p = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru -Wait -NoNewWindow -RedirectStandardOutput (Join-Path $sampleRoot "$case.out.txt") -RedirectStandardError (Join-Path $sampleRoot "$case.err.txt")
    Add-Result $case $p.ExitCode ''
    return $p.ExitCode
}

# 1. Diagnostics path through a junction that actually targets the store must be rejected.
$junctionCase = Join-Path $sampleRoot 'junction'
New-Item -ItemType Directory -Path (Join-Path $junctionCase 'store') -Force | Out-Null
$junctionPath = Join-Path $junctionCase 'store-link'
New-Item -ItemType Junction -Path $junctionPath -Target (Join-Path $junctionCase 'store') | Out-Null
$before = (Get-ChildItem (Join-Path $junctionCase 'store') -Force -Recurse | Measure-Object).Count
$code = Invoke-Host @('--store-root', (Join-Path $junctionCase 'store'), '--diagnostics-dir', (Join-Path $junctionPath 'logs')) 'diagnostics-junction'
$after = (Get-ChildItem (Join-Path $junctionCase 'store') -Force -Recurse | Measure-Object).Count
if ($code -ne 2) { throw "diagnostics-junction expected exit 2, got $code" }
if ($before -ne $after) { throw "diagnostics-junction wrote the store ($before -> $after)." }
Write-Host 'diagnostics-junction: store unchanged' -ForegroundColor Green

# 2. A junction used as the store root itself must be rejected.
$code = Invoke-Host @('--store-root', $junctionPath, '--diagnostics-dir', (Join-Path $sampleRoot 'diag2')) 'store-junction'
if ($code -ne 2) { throw "store-junction expected exit 2, got $code" }

# 3. A plain diagnostics directory inside the store must be rejected.
$insideStore = Join-Path $sampleRoot 'inside-store'
New-Item -ItemType Directory -Path (Join-Path $insideStore 'store') -Force | Out-Null
$code = Invoke-Host @('--store-root', (Join-Path $insideStore 'store'), '--diagnostics-dir', (Join-Path $insideStore 'store\logs')) 'diagnostics-inside-store'
if ($code -ne 2) { throw "diagnostics-inside-store expected exit 2, got $code" }

# 4. Empty and invalid path values must return 2, not crash.
$emptyCase = Join-Path $sampleRoot 'empty'
New-Item -ItemType Directory -Path $emptyCase -Force | Out-Null
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $exe
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$psi.ArgumentList.Add('--store-root')
$psi.ArgumentList.Add('')
$psi.ArgumentList.Add('--diagnostics-dir')
$psi.ArgumentList.Add((Join-Path $emptyCase 'diag'))
$p = [System.Diagnostics.Process]::Start($psi)
$p.WaitForExit()
Add-Result 'empty-store-root' $p.ExitCode ''
if ($p.ExitCode -ne 2) { throw "empty-store-root expected exit 2, got $($p.ExitCode)" }

$invalidChar = Join-Path $sampleRoot 'invalid|path'
$code = Invoke-Host @('--store-root', $invalidChar, '--diagnostics-dir', (Join-Path $sampleRoot 'diag3')) 'invalid-path-char'
if ($code -ne 2) { throw "invalid-path-char expected exit 2, got $code" }

# 5. Real mixed-case dual process: same directory, different spelling, one primary one secondary.
$caseRoot = Join-Path $sampleRoot 'CaseStore'
New-Item -ItemType Directory -Path $caseRoot -Force | Out-Null
Set-Content -Encoding utf8 -NoNewline -Path (Join-Path $caseRoot 'sentinel.txt') -Value 'case sentinel'
$caseDiagnostics = Join-Path $sampleRoot 'case-diag'
New-Item -ItemType Directory -Path $caseDiagnostics -Force | Out-Null
$primary = Start-Process -FilePath $exe -ArgumentList @('--no-plugins', '--store-root', $caseRoot, '--diagnostics-dir', $caseDiagnostics) -PassThru -NoNewWindow
$deadline = (Get-Date).AddSeconds(15)
while ((Get-Date) -lt $deadline -and $primary.MainWindowHandle -eq 0 -and -not $primary.HasExited) {
    Start-Sleep -Milliseconds 200
    $primary.Refresh()
}
if ($primary.HasExited) { throw 'Mixed-case primary exited before showing a window.' }
$secondary = Start-Process -FilePath $exe -ArgumentList @('--no-plugins', '--store-root', $caseRoot.ToLowerInvariant(), '--diagnostics-dir', $caseDiagnostics) -PassThru -Wait -NoNewWindow
Add-Result 'mixed-case-secondary' $secondary.ExitCode ''
if ($secondary.ExitCode -ne 0) { throw "mixed-case secondary expected exit 0, got $($secondary.ExitCode)" }

Add-Type -Namespace S0Instance -Name Win32 -MemberDefinition '[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);'
[S0Instance.Win32]::PostMessage($primary.MainWindowHandle, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
$primaryClosed = $primary.WaitForExit(10000)
if (-not $primaryClosed) {
    Stop-Process -Id $primary.Id -Force -ErrorAction SilentlyContinue
    throw 'Mixed-case primary did not close.'
}
Add-Result 'mixed-case-primary-close' $primary.ExitCode ''
if ($primary.ExitCode -ne 0) { throw "mixed-case primary expected exit 0, got $($primary.ExitCode)" }
if ((Get-ChildItem $caseRoot -Force -Recurse | Measure-Object).Count -ne 1) {
    throw 'Mixed-case store changed unexpectedly.'
}

$results | Format-Table Case, ExitCode, Detail -AutoSize | Out-String | Write-Host
Write-Host "INSTANCE ISOLATION: PASS (samples=$sampleRoot)" -ForegroundColor Green
exit 0
