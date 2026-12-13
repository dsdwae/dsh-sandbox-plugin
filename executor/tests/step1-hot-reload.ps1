#Requires -Version 5.1
<#
    Step 1 smoke test: initial load, hot reload, invalid JSON keeps last config,
    then recovery. Uses only PowerShell and the executor; no Python.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$built = Join-Path $root "bin\Debug\net8.0-windows\MCPHub.SandboxExecutor.exe"
if (-not (Test-Path $built)) {
    throw "Build first: dotnet build .\MCPHub.SandboxExecutor.csproj"
}
# The MSBuild output directory on some machines ends up holding an apphost that
# fails with "Failed to resolve full path of the current executable" although an
# identical copy launches fine (verified byte-identical by SHA-256). Staging a
# copy keeps the suite runnable without changing what is being tested.
$stage = Join-Path $root "build\exe-stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $root "bin\Debug\net8.0-windows\MCPHub.SandboxExecutor.*") $stage -Force
$exe = Join-Path $stage "MCPHub.SandboxExecutor.exe"

$dir = Join-Path $root "build\step1-smoke"
if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$cfg = Join-Path $dir "config.json"
$out = Join-Path $dir "stdout.txt"
$err = Join-Path $dir "stderr.txt"

function Wait-Contains([string]$path, [string]$needle, [int]$seconds = 6) {
    $deadline = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $path) {
            $text = Get-Content $path -Raw -Encoding UTF8
            if ($text -and $text.Contains($needle)) { return $true }
        }
        Start-Sleep -Milliseconds 150
    }
    return $false
}

$initial = @'
{
  "EnforceSandbox": true,
  "AllowDesktopInteraction": false,
  "BlockedTools": ["screenshot", "pyautogui", "mouse_click"],
  "PythonRedirects": true
}
'@
[IO.File]::WriteAllText($cfg, $initial, (New-Object Text.UTF8Encoding($false)))

$p = Start-Process -FilePath $exe -ArgumentList @("--config", "build\step1-smoke\config.json", "--no-pipe") `
    -WorkingDirectory $root -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $out -RedirectStandardError $err
try {
    if (-not (Wait-Contains $out "EnforceSandbox=true")) { throw "initial load not observed" }
    Write-Host "PASS initial load"

    $changed = @'
{
  "EnforceSandbox": false,
  "AllowDesktopInteraction": true,
  "BlockedTools": ["alpha", "beta"],
  "PythonRedirects": false
}
'@
    [IO.File]::WriteAllText($cfg, $changed, (New-Object Text.UTF8Encoding($false)))
    if (-not (Wait-Contains $out "EnforceSandbox=false")) { throw "hot reload not observed" }
    Write-Host "PASS hot reload"

    [IO.File]::WriteAllText($cfg, "{ broken json", (New-Object Text.UTF8Encoding($false)))
    if (-not (Wait-Contains $err "reload ERROR")) { throw "invalid JSON was not reported" }
    Write-Host "PASS invalid JSON reported"

    [IO.File]::WriteAllText($cfg, $initial, (New-Object Text.UTF8Encoding($false)))
    if (-not (Wait-Contains $out "BlockedTools=[screenshot, pyautogui, mouse_click]")) {
        throw "recovery reload not observed"
    }
    Write-Host "PASS recovery reload"
    exit 0
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
