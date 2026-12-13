#Requires -Version 5.1
<#
    Installs the executor and the keeper binary into the user's profile.
    Elevation is NOT required: everything is copied under %UserProfile%, and the
    keeper is started on demand from the settings page (one UAC prompt at that
    moment). Run elevated only if you want this script to remove a legacy
    scheduled task left by an older installation.
#>param(
    [Parameter(Mandatory = $true)]
    [string]$SourceExecutor,
    [Parameter(Mandatory = $true)]
    [string]$SourceProvisioner,
    [string]$InstallDir = (Join-Path $env:USERPROFILE '.dsh\sandbox\executor'),
    [string]$StationName = 'MCPHubSandbox',
    [string]$TaskName = 'MCPHubSandboxKeeper'
)

$ErrorActionPreference = 'Stop'
$DshSandboxDir = Join-Path $env:USERPROFILE '.dsh\sandbox'
$LegacyConfigPath = Join-Path $env:LOCALAPPDATA 'MCPHub\sandbox.json'

if (-not (Test-Path (Join-Path $SourceExecutor 'MCPHub.SandboxExecutor.exe'))) {
    throw "MCPHub.SandboxExecutor.exe not found under $SourceExecutor"
}
if (-not (Test-Path (Join-Path $SourceProvisioner 'MCPHub.WindowStationProvisioner.exe'))) {
    throw "MCPHub.WindowStationProvisioner.exe not found under $SourceProvisioner"
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
Copy-Item (Join-Path $SourceExecutor '*') $InstallDir -Recurse -Force
Copy-Item (Join-Path $SourceProvisioner '*') $InstallDir -Recurse -Force

$configDir = $DshSandboxDir
New-Item -ItemType Directory -Force -Path $configDir | Out-Null
$configPath = Join-Path $configDir 'sandbox.json'
if (-not (Test-Path $configPath) -and (Test-Path $LegacyConfigPath)) {
    Copy-Item $LegacyConfigPath $configPath -Force
}
if (Test-Path $configPath) {
    $config = Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
} else {
    $config = [pscustomobject]@{
        EnforceSandbox = $true
        AllowDesktopInteraction = $false
        BlockedTools = @('screenshot', 'pyautogui', 'mouse_click')
        PythonRedirects = $true
        EnableNetwork = $true
        PrivateWindowStation = ''
    }
}
if ($config.PSObject.Properties.Name -notcontains 'PrivateWindowStation') {
    $config | Add-Member -NotePropertyName PrivateWindowStation -NotePropertyValue $StationName
} else {
    $config.PrivateWindowStation = $StationName
}
$config | ConvertTo-Json -Depth 10 | Set-Content $configPath -Encoding UTF8
# Set-Content -Encoding UTF8 in Windows PowerShell 5.1 emits a BOM, and the
# plugin's JSON reader (and any strict JSON parser) rejects a leading BOM.
# Rewrite the same text as BOM-less UTF-8.
[IO.File]::WriteAllText($configPath, [IO.File]::ReadAllText($configPath), (New-Object Text.UTF8Encoding($false)))

$action = New-ScheduledTaskAction -Execute (Join-Path $InstallDir 'MCPHub.WindowStationProvisioner.exe') `
    -Argument "$StationName --keep"

# The keeper is no longer a scheduled task. Screen protection is started from the
# settings page, which raises exactly one UAC prompt and opens a console window
# that tells the user to keep it open. Nothing elevated runs until that click.
# This block only removes a task left behind by an older installation, which does
# need elevation, so it is skipped (with a note) when the script is not elevated.
$legacy = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
if ($legacy) {
    $isAdmin = (New-Object Security.Principal.WindowsPrincipal(
        [Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($isAdmin) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        Write-Host "Removed legacy scheduled task: $TaskName"
    } else {
        Write-Warning "A legacy scheduled task '$TaskName' exists. Re-run this script as administrator to remove it."
    }
}

Write-Host "Installed executor: $InstallDir"
Write-Host "Private WindowStation: $StationName"
Write-Host "Config: $configPath"
Write-Host "Screen protection: started on demand from the settings page (one UAC prompt)"
Write-Host "Set the DSH plugin executorPath to:"
Write-Host "  $(Join-Path $InstallDir 'MCPHub.SandboxExecutor.exe')"
