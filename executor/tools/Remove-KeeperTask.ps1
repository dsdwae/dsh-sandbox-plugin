#Requires -Version 5.1
<#
    Removes the legacy keeper scheduled task.

    The keeper is no longer a scheduled task: screen protection is started on
    demand from the settings page, which raises one UAC prompt and opens a
    console window that explains itself. This script only cleans up an
    installation made by an older version.
#>
param(
    [string]$TaskName = 'MCPHubSandboxKeeper'
)

$ErrorActionPreference = 'Stop'

$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if (-not $task) {
    Write-Host "No scheduled task named '$TaskName'; nothing to remove."
    return
}

Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
Write-Host "Removed scheduled task '$TaskName'."

$station = 'MCPHubSandbox'
$provisioner = Join-Path $env:USERPROFILE '.dsh\sandbox\executor\MCPHub.WindowStationProvisioner.exe'
if (Test-Path $provisioner) {
    & $provisioner --check $station *> $null
    if ($LASTEXITCODE -eq 0) {
        Write-Host "The private WindowStation '$station' is still held by a running keeper process."
        Write-Host "Close that keeper window (or restart) to release it."
    } else {
        Write-Host "Private WindowStation '$station' is not held."
    }
}
