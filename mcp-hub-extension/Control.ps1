param(
    [ValidateSet('status', 'start', 'stop', 'restart')]
    [string]$Action = 'status',
    [string]$TaskName = 'MCPHubSandboxKeeper',
    [string]$StationName = 'MCPHubSandbox'
)

$ErrorActionPreference = 'Stop'
$task = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue

switch ($Action) {
    'status' {
        if ($task) {
            Write-Host "task=$($task.TaskName) state=$($task.State)"
        } else {
            Write-Host "task=$TaskName missing"
        }
        $provisioner = Join-Path $env:USERPROFILE '.dsh\sandbox\executor\MCPHub.WindowStationProvisioner.exe'
        if (Test-Path $provisioner) {
            & $provisioner --check $StationName
        }
    }
    'start' {
        if (-not $task) { throw "scheduled task $TaskName is not installed; run Install.ps1 elevated" }
        Start-ScheduledTask -TaskName $TaskName
        Write-Host "started $TaskName"
    }
    'stop' {
        if (-not $task) { throw "scheduled task $TaskName is not installed" }
        Stop-ScheduledTask -TaskName $TaskName
        Write-Host "stopped $TaskName"
    }
    'restart' {
        if (-not $task) { throw "scheduled task $TaskName is not installed" }
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 300
        Start-ScheduledTask -TaskName $TaskName
        Write-Host "restarted $TaskName"
    }
}
