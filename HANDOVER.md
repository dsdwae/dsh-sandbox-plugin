# dsh-sandbox-plugin — handover

## Build

```powershell
# plugin JS syntax
powershell -NoProfile -Command "node --check index.js"   # only if node is on PATH

# executor (+ provisioner, probe)
Set-Location "E:\ink\dsh-sandbox-plugin\executor"
dotnet build MCPHub.SandboxExecutor.csproj -c Release
dotnet build .\tools\WindowStationProvisioner\WindowStationProvisioner.csproj -c Release
dotnet build .\tools\DesktopProbe\DesktopProbe.csproj -c Release
```

Tests (they use `bin\Debug`, so build Debug too). Two constraints: all three bind
the same pipe name, so run them serially, and the plugin's own executor must be
stopped first or the test client attaches to it instead of the test instance —
disable the plugin in the profile patch, or stop the executor, before running.

```powershell
dotnet build MCPHub.SandboxExecutor.csproj -c Debug
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\step1-hot-reload.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\step2-pipe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\step3-sandbox.ps1
```

Last verified run on this machine (2026-12-13): 4 / 6 / 6 PASS in 2.5 / 1.7 / 3 s.

## Install / update

Deploying new binaries needs no elevation (the install directory is under the
user profile). Start from a stopped executor: an update cannot overwrite a
running `.dll`. The helper does stop + copy + optional pipe probe:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tools\Deploy-Executor.ps1 -Wait 1 -Probe
```

Run it from a shell **outside** the sandbox. A sandboxed shell cannot terminate
its own supervisor and cannot raise UAC, so when the plugin is active, disable it
in the profile patch first (the toggle applies in a few seconds) and re-enable it
afterwards.

Equivalent manual steps:

```powershell
Get-Process MCPHub.SandboxExecutor -ErrorAction SilentlyContinue | Stop-Process -Force
$inst = "$env:USERPROFILE\.dsh\sandbox\executor"
Copy-Item .\bin\Release\net8.0-windows\MCPHub.SandboxExecutor.{exe,dll} $inst -Force
```

Installing/hardening the keeper needs elevation **once**:

```powershell
# from an elevated PowerShell
E:\ink\dsh-sandbox-plugin\mcp-hub-extension\Install.ps1 `
  -SourceExecutor    E:\ink\dsh-sandbox-plugin\executor\bin\Release\net8.0-windows `
  -SourceProvisioner E:\ink\dsh-sandbox-plugin\executor\tools\WindowStationProvisioner\bin\Release\net8.0-windows
```

It copies both binaries, pins `PrivateWindowStation=MCPHubSandbox` in
`sandbox.json`, and registers `MCPHubSandboxKeeper` with the self-healing
trigger (logon + every minute, `IgnoreNew`) and friendlier settings (no battery
stop, unlimited runtime). Re-run it after changing task flags.

Enable/disable the plugin in the **profile** patch, not the plugin package:

```text
C:\Users\<user>\.dsh\profiles\desktop\cordis.patch.yml
  - id: mcp-hub-sandbox
    disabled: false        # keep this OUTSIDE the dsh-skin managed block
```

A DSH restart is required for the Host half to load or unload. The Client half
additionally needs the restart to render the shield button.

## Acceptance check (no DSH restart needed)

```powershell
# 1. keeper + private WindowStation
Get-ScheduledTask MCPHubSandboxKeeper | Select-Object State
& "$env:USERPROFILE\.dsh\sandbox\executor\MCPHub.WindowStationProvisioner.exe" --check

# 2. is the current shell sandboxed? (run it as the pwsh tool, not from a normal terminal)
$env:TEMP          # expect ...\.dsh\sandbox\runtime\<session>\profile\...
```

## Runtime paths

```text
%UserProfile%\.dsh\sandbox\sandbox.json
%UserProfile%\.dsh\sandbox\executor\MCPHub.SandboxExecutor.exe
%UserProfile%\.dsh\sandbox\executor\MCPHub.WindowStationProvisioner.exe
%UserProfile%\.dsh\sandbox\logs\keeper.log
%UserProfile%\.dsh\sandbox\runtime\<session>\          per-session temp/profile
%LocalAppData%\Packages\mcphubsandbox\                 stable AppContainer profile
```

## Host routes

```text
GET  /plugins/dsh-sandbox/state
POST /plugins/dsh-sandbox/config          { enforceSandbox, allowDesktopInteraction,
                                            enableNetwork, privateWindowStation,
                                            extraRoots, blockedTools }
POST /plugins/dsh-sandbox/desktop         { action: "start" | "stop" }
GET  /plugins/dsh-sandbox/audit/export    (attachment: sandbox-audit-<ts>.jsonl)
POST /plugins/dsh-sandbox/audit/clear     (empties ring + deletes the file)
POST /plugins/dsh-sandbox/open-config     (opens Notepad)
```

`state` returns `config`, `configPath`, `executorPath`, `online`, `degraded`,
`health`, `sandboxOn`, `roots { working, extra }`,
`desktop { requested, active, keeperInstalled, keeperRunning, warning }`,
`stats { commands, lastCommandAt, since }` and
`audit { entries, error? }`. Audit entries are translated to camelCase here so
the pipe keeps its PascalCase envelope.

## Client slots

```text
shell.overlay                           draggable sandbox console
conversation.input.left                 round shield button
conversation.session.header.utilities   sandbox badge (state dot)
settings.section                        sandbox settings page
settings.section.icon                   shield nav icon
```

## Visual verification without the DSH page

The DSH web page needs an auth token, so the plugin UI is verified by rendering
the real `client.js` in a local harness and screenshotting it with Edge headless:

```powershell
$edge="C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe"
& $edge --headless=new --disable-gpu --hide-scrollbars --window-size=1180,940 `
  --virtual-time-budget=6000 --screenshot="docs\screenshots\page.png" `
  "file:///E:/ink/dsh-sandbox-plugin/docs/ui-harness/index.html?surface=page"
```

`?surface=console` renders the floating console instead. The harness
(`docs/ui-harness/`) supplies a minimal React runtime, a fake module loader and
a fixture `/state`; a change to `client.js` shows up on the next screenshot. It
is a local tool only and is not part of the shipped package.

## Next steps

1. Visually verify the settings page and the floating console after a DSH
   restart (the page is rendered by `settings.section`, the console by
   `shell.overlay`).
2. Decide the packaging story: `dist/` still ships `scripts\Install-Keeper.ps1`
   and `scripts\Install-Executor.ps1` that are not in the working tree, and the
   ZIP predates the keeper/audit changes. `dist/` is currently git-ignored.
3. Consider widening interception beyond `pwsh` — the file tools
   (`read`/`write`/`edit`/`glob`/`grep`) are still outside the sandbox.
4. Root-cause the `Remove-Item` denial inside the sandbox (the .NET delete APIs
   work, the cmdlet does not).

## Archive

Full historical notes and the old review are under `docs/archive/`. They are
cold storage; do not load them for routine work.
