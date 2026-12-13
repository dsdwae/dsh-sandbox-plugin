#Requires -Version 5.1
<#
    Step 2 smoke test: start the executor, connect to the named pipe,
    send Ping / GetConfig / ExecuteTool / unknown action, and verify responses.
    The pipe frame is 4-byte little-endian length + UTF-8 JSON.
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

$dir = Join-Path $root "build\step2-smoke"
if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$cfg = Join-Path $dir "sandbox.json"
$out = Join-Path $dir "stdout.txt"
$err = Join-Path $dir "stderr.txt"
$json = @'
{
  "EnforceSandbox": true,
  "AllowDesktopInteraction": false,
  "BlockedTools": ["screenshot", "pyautogui", "mouse_click"],
  "PythonRedirects": true
}
'@
[IO.File]::WriteAllText($cfg, $json, (New-Object Text.UTF8Encoding($false)))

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
    $json = $message | ConvertTo-Json -Depth 10 -Compress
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
    finally {
        $pipe.Dispose()
    }
}

$p = Start-Process -FilePath $exe -ArgumentList @("--config", "build\step2-smoke\sandbox.json") `
    -WorkingDirectory $root -PassThru -WindowStyle Hidden `
    -RedirectStandardOutput $out -RedirectStandardError $err
try {
    if (-not (Wait-Contains $out "listening on")) { throw "pipe listener did not start" }
    Write-Host "PASS pipe listener"

    $ping = Send-Pipe @{ RequestId = "ping-1"; Action = "Ping"; Payload = @{} }
    if (-not $ping.Success -or $ping.Result.Step -ne 3) { throw "ping failed: $($ping | ConvertTo-Json -Compress)" }
    Write-Host "PASS Ping"

    $cfgResult = Send-Pipe @{ RequestId = "cfg-1"; Action = "GetConfig"; Payload = @{} }
    if (-not $cfgResult.Success -or -not $cfgResult.Result.EnforceSandbox) { throw "GetConfig failed" }
    Write-Host "PASS GetConfig"

    $exec = Send-Pipe @{ RequestId = "exec-1"; Action = "ExecuteTool"; Payload = @{} }
    if ($exec.Success -or $exec.Error.Code -ne "BAD_REQUEST") { throw "ExecuteTool should reject a missing payload" }
    Write-Host "PASS ExecuteTool validation"

    $work = Join-Path $dir "work"
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $run = Send-Pipe @{ RequestId = "exec-2"; Action = "ExecuteTool"; Payload = @{
        SessionId = "s2"; WorkingDirectory = $work
        CommandLine = 'cmd.exe /c "echo step2-ok"'
        EnvironmentVariables = @{}; ToolName = "pwsh"
    } }
    if (-not $run.Success -or $run.Result.StdOut -notmatch "step2-ok") {
        throw "ExecuteTool real run failed: $($run | ConvertTo-Json -Depth 8 -Compress)"
    }
    Write-Host "PASS ExecuteTool real run"

    $unknown = Send-Pipe @{ RequestId = "unknown-1"; Action = "NoSuchAction"; Payload = @{} }
    if ($unknown.Success -or $unknown.Error.Code -ne "UNKNOWN_ACTION") { throw "unknown action not rejected" }
    Write-Host "PASS unknown action"
    exit 0
}
finally {
    if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
}
