#Requires -Version 5.1
<#
    Deploys freshly built executor binaries into the runtime install directory.

    Why this exists: the running executor holds its own DLL open, so an update
    must stop it first. That is trivial from a normal (unconfined) shell, but a
    shell that is already running *inside* the sandbox cannot terminate its own
    supervisor, so this script is the out-of-band path. The plugin's autoStart
    brings the executor back on the next pwsh call.

    Usage:
      powershell -NoProfile -ExecutionPolicy Bypass -File .\Deploy-Executor.ps1
      powershell -NoProfile -ExecutionPolicy Bypass -File .\Deploy-Executor.ps1 -Wait 5 -Probe
#>
param(
    [string]$Source = (Join-Path (Split-Path -Parent $PSScriptRoot) 'bin\Release\net8.0-windows'),
    [string]$InstallDir = (Join-Path $env:USERPROFILE '.dsh\sandbox\executor'),
    [int]$Wait = 0,
    [switch]$Probe
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path (Join-Path $Source 'MCPHub.SandboxExecutor.dll'))) {
    throw "built executor not found under $Source; run dotnet build -c Release first"
}
if (-not (Test-Path $InstallDir)) {
    throw "install dir not found: $InstallDir"
}

$running = Get-Process MCPHub.SandboxExecutor -ErrorAction SilentlyContinue
if ($running) {
    foreach ($p in @($running)) {
        try {
            Stop-Process -Id $p.Id -Force -ErrorAction Stop
            Write-Host "stopped executor pid=$($p.Id)"
        } catch {
            throw "cannot stop executor pid=$($p.Id): $($_.Exception.Message). Run this from a shell outside the sandbox."
        }
    }
    if ($Wait -gt 0) { Start-Sleep -Seconds $Wait } else { Start-Sleep -Milliseconds 800 }
}

foreach ($name in 'MCPHub.SandboxExecutor.exe', 'MCPHub.SandboxExecutor.dll') {
    Copy-Item (Join-Path $Source $name) $InstallDir -Force
}
$deployed = Get-Item (Join-Path $InstallDir 'MCPHub.SandboxExecutor.dll')
Write-Host "deployed $($deployed.FullName) ($($deployed.LastWriteTime))"

if ($Probe) {
    Push-Location $InstallDir
    try {
        $p = Start-Process -FilePath (Join-Path $InstallDir 'MCPHub.SandboxExecutor.exe') -PassThru -WindowStyle Hidden `
            -RedirectStandardOutput (Join-Path $env:TEMP 'dsh-sandbox-probe-out.txt') `
            -RedirectStandardError (Join-Path $env:TEMP 'dsh-sandbox-probe-err.txt')
        $deadline = (Get-Date).AddSeconds(20)
        while ((Get-Date) -lt $deadline) {
            $log = Get-Content (Join-Path $env:TEMP 'dsh-sandbox-probe-out.txt') -Raw -ErrorAction SilentlyContinue
            if ($log -match 'listening on') { break }
            Start-Sleep -Milliseconds 250
        }
        $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'MCPHubSandboxExecutor', [System.IO.Pipes.PipeDirection]::InOut)
        $pipe.Connect(5000)
        $bytes = [Text.Encoding]::UTF8.GetBytes('{"RequestId":"probe","Action":"Ping","Payload":{}}')
        $pipe.Write([BitConverter]::GetBytes([int]$bytes.Length), 0, 4)
        $pipe.Write($bytes, 0, $bytes.Length)
        $pipe.Flush()
        $header = New-Object byte[] 4
        $pipe.Read($header, 0, 4) | Out-Null
        $len = [BitConverter]::ToInt32($header, 0)
        $buf = New-Object byte[] $len
        $got = 0
        while ($got -lt $len) {
            $n = $pipe.Read($buf, $got, $len - $got)
            if ($n -le 0) { break }
            $got += $n
        }
        $pipe.Dispose()
        $pong = [Text.Encoding]::UTF8.GetString($buf, 0, $got) | ConvertFrom-Json
        Write-Host "probe: success=$($pong.Success) health=$($pong.Result.Health.DesktopIsolation) sid=$($pong.Result.AppContainerSid)"
    } finally {
        Pop-Location
    }
}
