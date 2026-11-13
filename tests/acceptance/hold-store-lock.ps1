param(
    [Parameter(Mandatory = $true)][string]$LockPath,
    [Parameter(Mandatory = $true)][string]$DurableMarker,
    [Parameter(Mandatory = $true)][string]$LockedMarker,
    [int]$HoldSeconds = 20
)

$ErrorActionPreference = 'Stop'
$deadline = (Get-Date).AddSeconds(60)
while (!(Test-Path $DurableMarker)) {
    if ((Get-Date) -gt $deadline) { throw 'durable marker not observed' }
    Start-Sleep -Milliseconds 50
}

$stream = [System.IO.File]::Open($LockPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
try {
    Set-Content -Path $LockedMarker -Value ("pid={0}; at={1:O}" -f $PID, (Get-Date))
    Start-Sleep -Seconds $HoldSeconds
}
finally {
    $stream.Dispose()
}
