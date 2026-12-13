# MCP Hub extension (optional)

The DSH sandbox plugin is the primary product. This optional extension is for
MCP Hub acting as installer/controller around the plugin; the plugin itself
does not require MCP Hub.

## Install

Run elevated:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Install.ps1 `
  -SourceExecutor "E:\ink\dsh-sandbox-plugin\executor\bin\Debug\net8.0-windows" `
  -SourceProvisioner "E:\ink\dsh-sandbox-plugin\executor\tools\WindowStationProvisioner\bin\Release\net8.0-windows"
```

It:

- copies the executor to `%UserProfile%\.dsh\sandbox\executor`;
- copies the WindowStation provisioner;
- ensures `%UserProfile%\.dsh\sandbox\sandbox.json` has
  `"PrivateWindowStation": "MCPHubSandbox"` without touching other fields;
- registers/starts a per-logon scheduled task holding the private WindowStation
  (the keeper).

Verified in the MCP Hub portable build: the Settings -> Sandbox extension
"Install or repair" button ran this script through UAC, installed the local
executor, and created the `MCPHubSandboxKeeper` task. The task-state was
`Running`, and the private WindowStation stayed available after the manual
keeper was no longer the only holder.

The task is required because a named WindowStation object disappears when the
last holder exits. MCP Hub can start/stop the task from its controller UI.

## Control

MCP Hub (or the user) can inspect/start/stop the keeper task:

```powershell
powershell -NoProfile -File .\Control.ps1 status
powershell -NoProfile -File .\Control.ps1 start
powershell -NoProfile -File .\Control.ps1 stop
powershell -NoProfile -File .\Control.ps1 restart
```

`status` also runs the provisioner's `--check` when its installed copy exists.

## Plugin config

Point the DSH plugin's `executorPath` at:

```text
%UserProfile%\.dsh\sandbox\executor\MCPHub.SandboxExecutor.exe
```

or set `MCPHUB_SANDBOX_EXECUTOR` before the DSH Host starts. The plugin's
default resolver also checks that location.
