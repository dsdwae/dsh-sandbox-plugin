# MCP Hub Sandbox DSH plugin — memory

> Last updated: 2026-11-29.

## Status

- Bundle `@local/mcp-hub-sandbox` is installed and active in profile `desktop`
  as row `include:mcp-hub-sandbox`.
- Host half intercepts `pwsh`; Client half registers a compact sandbox control
  in `conversation.input.left`, immediately after the permission/plan controls.
- MCP Hub is **not** a runtime dependency. The plugin works without MCP Hub;
  MCP Hub is an optional, unfinished controller/installer extension.

## Client control

- Slots: `conversation.input.left` (catalog renders this after
  `conversation.input.permission` and `.plan`).
- Round 40px shield button styled with DSH theme tokens (matches the `+` and
  permission buttons); status dot shows protected/degraded/off.
- Clicking dispatches the Settings shortcut (`Ctrl+,`), and the sandbox
  `settings.section` is registered at order -100 so Settings opens directly on
  the sandbox page. No floating popover; no DOM access to other plugins.
- Settings page: start sandbox, screen protection/desktop isolation, network,
  executor/desktop/config status, refresh, and **修改配置文件** (Host
  `open-config` route opens Notepad).
- Routes: `GET /plugins/dsh-sandbox/state`, `POST /plugins/dsh-sandbox/config`,
  `POST /plugins/dsh-sandbox/open-config` through Host `webServer`.
- The Client half was added after the current DSH renderer started; a DSH
  restart is required to load it.
- P0 review fixes: `BlockedTools` matches command line (weak keyword filter);
  `PythonRedirects` is read; `ExecutionTimeoutMs` + request timeout;
  duplicate proxy removed; `Ping.Health` reports degraded desktop isolation.

## Verified through the installed DSH tool

```text
USERPROFILE=%UserProfile%\.dsh\sandbox\runtime\<session>\profile
TEMP=...\runtime\<session>\profile\AppData\Local\Packages\<profile>\AC\Temp
CWD=E:\ink\dsh-sandbox-plugin
Python 3.10.5
Node v24.21.0
requests 2.34.2
HTTPS=200
http 20/20 200
http-post=200
```

Desktop probe through the installed plugin:

```text
BitBlt=False
OpenInputDesktop=0 error=1
DESKTOP_DENIED
```

Nonzero exit test: `[exit code: 5]`.

Step 6 file checks through the installed plugin:

```text
OUTSIDE_WRITE_DENIED: UnauthorizedAccessException
WORKSPACE_WRITE_OK
```

## Implementation

- Host-only Cordis bundle: `sandbox-plugin/`.
- `index.js` listens to `tools/execute`; only tool `pwsh` is intercepted.
- Session cwd comes from `ctx.workingDirectory.ensure(exec.agent)` or
  `args.workdir`; command is passed as base64 `-EncodedCommand` to
  `powershell.exe`.
- Output value matches the `pwsh` tool output schema:
  `{ kind:'foreground', cwd, exitCode, signal, timedOut, aborted, timeoutMs,
  stdout:{text,truncated}, stderr:{text,truncated}, sandbox:{...} }`.
- `run_in_background` and `sandbox_permissions` are rejected (fail closed).
- Executor auto-start uses a non-detached `spawn` with `stdio:'ignore'`;
  detached spawn exited under the test host.
- Resolver: configured path if it exists, then
  `%UserProfile%\.dsh\sandbox\executor`, then legacy LocalAppData paths, then
  `MCPHUB_SANDBOX_EXECUTOR`.
- The plugin does not expose a config-writing tool; policy stays in
  `%UserProfile%\.dsh\sandbox\sandbox.json`.

## Important environment facts

- Executor `WorkingDirectory` and ancestors need AppContainer RX ACEs for
  PowerShell `Set-Location` to succeed. `SandboxRunner.PrepareTraversalAcl`
  grants RX on ancestors; no write.
- Private WindowStation `MCPHubSandbox` is held by the `MCPHubSandboxKeeper`
  scheduled task (`Running`), installed by the MCP Hub extension. The original
  manual keeper may still also be running.
- WinSta0/Default ACL remains untouched (17/9 ACE, custom=0).
- `PATH` ACL grant still fails for `C:\Program Files` (non-admin); Python runs
  via inherited Users RX.

## MCP Hub extension

- `mcp-hub-extension/Install.ps1` is an optional elevated installer/controller:
  copies executor/provisioner, sets `PrivateWindowStation`, and installs a
  per-logon keeper scheduled task.
- **Verified**: MCP Hub portable Settings -> Sandbox extension -> Install or
  repair ran the script through UAC, installed the local executor, and created
  the `MCPHubSandboxKeeper` task (`Running`). The desktop probe still returned
  `DESKTOP_DENIED` with the task keeper.
- MCP Hub GUI controller is implemented on the Settings page: executor status,
  keeper status, config path, start/stop executor, open config, install/repair.
  The install button was exercised from the portable build; it launched the
  elevated installer and created the task.
- The script does not install the DSH plugin; DSH `plugin_manager` owns that.

## Known limitations

- Background `run_in_background` unsupported.
- Per-call sandbox escalation rejected.
- Plugin intercepts all `pwsh` calls globally; this is intended.
- MCP Hub controller labels are bilingual literals rather than full 21-locale
  resources.
- The Client control needs a DSH restart; only Host registration was checked
  before that restart.
- Old `%LOCALAPPDATA%\MCPHub` data remains but is not used by this plugin or the
  portable MCP Hub.
- Remaining review backlog: network allowlist/logging, ACL warning aggregation,
  AppContainer profile GC, CHANGELOG/CONTRIBUTING.

## Next

1. Restart DSH and verify the composer sandbox control (placement, styling,
   toggles, degraded warning).
2. Add network allowlist/logging and profile GC if requested.
