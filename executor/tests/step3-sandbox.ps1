#Requires -Version 5.1
<#
    Step 3 smoke test: auto-create config, start executor, run a sandboxed
    command, capture stdout/stderr, verify workspace write is allowed while an
    outside write is denied, verify TEMP/profile redirects, and blocked tools.
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

$built = Join-Path $root "bin\Debug\net8.0-windows\MCPHub.SandboxExecutor.exe"
if (-not (Test-Path $built)) { throw "Build first: dotnet build .\MCPHub.SandboxExecutor.csproj" }
# The MSBuild output directory on some machines ends up holding an apphost that
# fails with "Failed to resolve full path of the current executable" although an
# identical copy launches fine (verified byte-identical by SHA-256). Staging a
# copy keeps the suite runnable without changing what is being tested.
$stage = Join-Path $root "build\exe-stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null
Copy-Item (Join-Path $root "bin\Debug\net8.0-windows\MCPHub.SandboxExecutor.*") $stage -Force
$exe = Join-Path $stage "MCPHub.SandboxExecutor.exe"

$dir = Join-Path $root "build\step3-smoke"
if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$work = Join-Path $dir "work"
New-Item -ItemType Directory -Force -Path $work | Out-Null
$cfg = Join-Path $dir "sandbox.json"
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

function Send-Pipe([hashtable]$message) {
    $json = $message | ConvertTo-Json -Depth 12 -Compress
    $bytes = [Text.Encoding]::UTF8.GetBytes($json)
    $pipe = New-Object System.IO.Pipes.NamedPipeClientStream(
        ".", "MCPHubSandboxExecutor", [System.IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(3000)
        $header = [BitConverter]::GetBytes([int]$bytes.Length)
        $pipe.Write($header, 0, 4)
        $pipe.Write($bytes, 0, $bytes.Length)
        $pipe.Flush()
        $responseHeader = New-Object byte[] 4
        $pipe.Read($responseHeader, 0, 4) | Out-Null
        $length = [BitConverter]::ToInt32($responseHeader, 0)
        $response = New-Object byte[] $length
        $got = 0
        while ($got -lt $length) {
            $n = $pipe.Read($response, $got, $length - $got)
            if ($n -le 0) { break }
            $got += $n
        }
        return [Text.Encoding]::UTF8.GetString($response, 0, $got) | ConvertFrom-Json
    }
    finally { $pipe.Dispose() }
}

# 1. Missing config must be generated automatically by a no-pipe start.
$autoCfg = Join-Path $dir "auto\sandbox.json"
$autoOut = Join-Path $dir "auto-out.txt"
$autoErr = Join-Path $dir "auto-err.txt"
$auto = Start-Process -FilePath $exe -ArgumentList @("--config", "build\step3-smoke\auto\sandbox.json", "--no-pipe") `
    -WorkingDirectory $root -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $autoOut -RedirectStandardError $autoErr
try {
    $deadline = (Get-Date).AddSeconds(5)
    while ((Get-Date) -lt $deadline -and -not (Test-Path $autoCfg)) { Start-Sleep -Milliseconds 150 }
    if (-not (Test-Path $autoCfg)) { throw "sandbox.json was not auto-created" }
    $autoJson = Get-Content $autoCfg -Raw | ConvertFrom-Json
    if (-not $autoJson.EnforceSandbox -or $autoJson.AllowDesktopInteraction) { throw "auto-config defaults are wrong" }
    Write-Host "PASS auto-create sandbox.json"
}
finally {
    if ($auto -and -not $auto.HasExited) { Stop-Process -Id $auto.Id -Force -ErrorAction SilentlyContinue }
}

# 2. Start the real solution with an explicit config.
$initial = @'
{
  "EnforceSandbox": true,
  "AllowDesktopInteraction": false,
  "BlockedTools": ["screenshot", "pyautogui", "mouse_click"],
  "PythonRedirects": true
}
'@
[IO.File]::WriteAllText($cfg, $initial, (New-Object Text.UTF8Encoding($false)))
$p = Start-Process -FilePath $exe -ArgumentList @("--config", "build\step3-smoke\sandbox.json") `
    -WorkingDirectory $root -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $out -RedirectStandardError $err
try {
    if (-not (Wait-Contains $out "listening on")) { throw "pipe listener did not start" }

    $ping = Send-Pipe @{ RequestId = "ping"; Action = "Ping"; Payload = @{} }
    if (-not $ping.Success -or $ping.Result.Step -ne 3 -or -not $ping.Result.AppContainerSid) { throw "Ping/Step 3 failed" }
    Write-Host "PASS Ping (Step 3, AppContainer SID present)"

    $echo = Send-Pipe @{
        RequestId = "echo"; Action = "ExecuteTool"
        Payload = @{
            SessionId = "s1"; WorkingDirectory = $work
            CommandLine = "cmd.exe /c echo sandbox-ok"; EnvironmentVariables = @{}; ToolName = "echo"
        }
    }
    if (-not $echo.Success -or $echo.Result.ExitCode -ne 0 -or $echo.Result.LaunchMethod -ne "AppContainer" -or $echo.Result.StdOut -notmatch "sandbox-ok") {
        throw "sandboxed echo failed: $($echo | ConvertTo-Json -Depth 8 -Compress)"
    }
    Write-Host "PASS sandboxed echo + captured stdout"

    $inside = Join-Path $work "allowed.txt"
    $outside = "C:\Users\Public\mcphub-sandbox-denied.txt"
    if (Test-Path $inside) { Remove-Item $inside -Force }
    if (Test-Path $outside) { Remove-Item $outside -Force }
    $batch = @'
@echo off
echo allowed>"%~dp0allowed.txt"
echo denied>"C:\Users\Public\mcphub-sandbox-denied.txt" 2>nul
echo done
'@
    [IO.File]::WriteAllText((Join-Path $work "write-test.cmd"), $batch, (New-Object Text.ASCIIEncoding))
    $write = Send-Pipe @{
        RequestId = "write"; Action = "ExecuteTool"
        Payload = @{
            SessionId = "s1"; WorkingDirectory = $work
            CommandLine = "cmd.exe /c write-test.cmd"; EnvironmentVariables = @{}; ToolName = "write"
        }
    }
    if (-not $write.Success -or $write.Result.ExitCode -ne 0) { throw "write test command failed" }
    if (-not (Test-Path $inside)) { throw "workspace write was not created" }
    if (Test-Path $outside) { throw "outside write was not denied" }
    Write-Host "PASS workspace write allowed, outside write denied"

    $envCheck = Send-Pipe @{
        RequestId = "env"; Action = "ExecuteTool"
        Payload = @{
            SessionId = "s1"; WorkingDirectory = $work
            CommandLine = 'powershell.exe -NoProfile -NonInteractive -Command "Write-Output $env:TEMP; Write-Output $env:USERPROFILE"'
            EnvironmentVariables = @{}; ToolName = "env"
        }
    }
    if (-not $envCheck.Success -or $envCheck.Result.StdOut -notmatch "\.dsh" -or
        $envCheck.Result.StdOut -notmatch "profile") {
        throw "TEMP/profile redirects were not observed: $($envCheck.Result.StdOut)"
    }
    Write-Host "PASS TEMP/profile redirects"

    $blocked = Send-Pipe @{
        RequestId = "blocked"; Action = "ExecuteTool"
        Payload = @{
            SessionId = "s1"; WorkingDirectory = $work
            CommandLine = "cmd.exe /c echo should-not-run"; EnvironmentVariables = @{}; ToolName = "screenshot"
        }
    }
    if ($blocked.Success -or $blocked.Error.Code -ne "TOOL_BLOCKED") { throw "blocked tool was not rejected" }
    Write-Host "PASS blocked tool rejected"

    exit 0
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
