# dsh-sandbox-plugin — current state

Updated: 2026-12-13 (late session).

## What it is

A DSH Host + Client plugin that intercepts `pwsh` tool calls and forwards them
to a standalone Windows AppContainer executor over
`\\.\pipe\MCPHubSandboxExecutor`; plus a C# executor under `executor/` that owns
AppContainer confinement, an optional private desktop, and an audit ledger.

The plugin works **without MCP Hub**. MCP Hub is only an optional helper.

## What actually enforces what

Three independent layers — do not conflate them:

1. **Filesystem scope (kernel).** Commands run under an AppContainer SID. The
   executor grants only: the working directory, configured extra roots, the
   sandbox runtime/profile directories, PATH tool directories (read/execute),
   and the program file. Everything else is default-deny for reads *and* writes.
   Changing language does not help: Python `open()` on an outside path raises
   `PermissionError` exactly like PowerShell. Verified 2026-12-13.
   - Exception that is not a bug: Windows system directories grant
     `ALL APPLICATION PACKAGES` read+execute, so `C:\Windows\win.ini` is
     readable inside the sandbox. Most Program Files toolchains behave the same
     way, which is why `SetNamedSecurityInfo failed` lines for those paths are
     harmless noise.
2. **Desktop / screen isolation (manual).** A private WindowStation held by an
   elevated keeper; the child gets `lpDesktop` pointing into it. Result:
   `BitBlt=False`, `OpenInputDesktop=0`, `DESKTOP_DENIED`. Only in force when the
   user switches it on.
3. **Keyword policy (coarse, user-owned).** `BlockedTools` is a substring match
   against tool name and the **plaintext** command. Ships **empty** now. It is a
   convenience filter, not a boundary: it can be evaded by spelling, and it
   produced false positives (a path containing `screenshots` blocked a legitimate
   Edge `--screenshot` run).

Audit is observational, not enforcement: it records outside-path references
inferred from the command line (`outside-path`) and policy keyword hits
(`blocked-tool`). It is not a kernel denial log.

## Surfaces

- **Settings page** (`settings.section` + icon): 运行状态 / 屏幕防护 / 允许访问的目录 /
  拦截关键词 / 越权记录 / 运行信息.
- **Floating console** (`shell.overlay`): draggable, position in
  `localStorage['dshsb.console.pos']`, opened from the header badge
  (`conversation.session.header.utilities`) or the composer shield
  (`conversation.input.left`), closed by × or Escape.
- **Styles are a `<style>` React element rendered inside each surface.** The
  earlier approach used a loader-provided `styles` global; when it was absent the
  guard silently skipped injection and the whole UI rendered as plain text.

## Keeper model (changed deliberately)

- **No scheduled task.** Screen protection is started on demand: the settings
  page calls `Start-Process -Verb RunAs` on
  `MCPHub.WindowStationProvisioner.exe <station> --keep`, which raises **one UAC
  prompt** and opens a console window.
- That window prints an English notice ("This window keeps desktop protection
  alive… PLEASE DO NOT CLOSE THIS WINDOW") and must stay open: the WindowStation
  lives only while a process holds it.
- The keeper re-reads `sandbox.json` every 2 s and exits as soon as protection is
  off, so switching protection off closes the window by itself (measured ~2 s).
- Default is **protection off** (`AllowDesktopInteraction: true`) in both the
  Host defaults and the shipped config.
- The legacy task `MCPHubSandboxKeeper` is gone; `executor/tools/Remove-KeeperTask.ps1`
  removes it from older installs.

## Audit ledger

- `%UserProfile%\.dsh\sandbox\audit\audit.jsonl`, JSONL, 2 MB rotation, 200-entry
  ring served as `GetAudit`. Commands are stored capped at **500 chars**.
- Export: `GET /plugins/dsh-sandbox/audit/export` → attachment
  `sandbox-audit-<timestamp>.jsonl` (falls back to the ring when the file is gone).
- Clear: `POST /plugins/dsh-sandbox/audit/clear` → empties ring, deletes file.
- The AppContainer SID is never granted the audit directory, so a confined
  process cannot rewrite or erase its own record.

## Install path

- The supported one-step install is the GitHub spec
  `github:dsdwae/dsh-sandbox-plugin` in the Plugins page. A bare package name
  does not resolve: the plugin is not published to npm.
- The package ships prebuilt binaries under `bundle/executor/`;
  `ensureExecutorInstalled()` copies anything missing into
  `%UserProfile%\.dsh\sandbox\executor` when the plugin loads, so no installer run
  is required. Verified against an empty `DSH_HOME` (8 files, second call no-op).
- **After changing the executor, rebuild Release and refresh `bundle/executor/`**
  or installed copies will ship stale binaries. The installed profile's copy
  takes precedence once it exists, so an old local install also masks the bundle.
- `package.json` `files` must keep `bundle/**`, or the published tarball drops the
  binaries.

## Bugs found and fixed during this work

- **BOM broke the settings page.** `Install.ps1` wrote `sandbox.json` with a BOM
  (Windows PowerShell `Set-Content -Encoding UTF8`); the Host's `JSON.parse`
  rejected it, so every `/state` read returned HTTP 500 since installation.
  Fixed in both places (strip leading BOM; write BOM-less).
- **`BlockedTools` had never worked.** It matched the base64 `-EncodedCommand`
  blob instead of the command. The Host now sends `AuditCommand` (plaintext) and
  the executor matches on that.
- **Multiple executors.** A named pipe allows several server instances on one
  name, so a failed reconnect silently spawned another executor with its own
  audit ring and ACL cache. Fixed with a `Local\MCPHub.SandboxExecutor` mutex; a
  second instance prints a message and exits 0.
- **Status poll deadlocked behind commands.** The executor serves one request at
  a time per connection, so a `/state` Ping queued behind a running command and
  timed out — a healthy sandbox looked offline. Every non-`ExecuteTool` pipe call
  now uses `requestIsolated` (a dedicated short-lived connection). Same bug bit
  the audit-clear route later; same fix.
- **`FileReadWriteExecute` mask did not restore delete.** `Remove-Item` and
  `cmd del` fail inside the sandbox with access denied even though
  `[IO.File]::Delete()` and `(Get-Item).Delete()` succeed on the same file and
  the ACL shows `(F)`. Root cause not proven; use the .NET delete APIs inside a
  sandboxed shell. MSBuild and most tooling are unaffected.
- **Close button was dead.** A `pointerdown` on the drag handle called
  `setPointerCapture`, which swallowed the close button's click. The drag handler
  now ignores presses starting on `button/input/textarea/select/a/[data-no-drag]`.

## Verification tooling (local, not shipped)

- `docs/ui-harness/` renders the **real `client.js`** with a minimal React
  runtime, a fake module loader and a fixture `/state`; screenshot with Edge
  headless (`?surface=page|console`, `&action=close`). This is how the UI is
  visually verified on a machine whose DSH page needs an auth token.
- `docs/ui-harness/route-test.mjs` imports the real `index.js`, mounts it on a
  fake web server and calls the real route handlers (state, config, desktop stop,
  audit export/clear). It deliberately never calls the protected "start" path,
  which would raise UAC.
- `docs/screenshots/` and `docs/ui-harness/out/` are generated; do not ship.

## Known issues / open items

- Only `pwsh` is intercepted. DSH `read`/`write`/`edit`/`glob`/`grep` run in the
  Host process, outside the sandbox, and can touch anything the user can. This is
  the largest remaining gap.
- Inside the sandbox `Remove-Item` / `cmd del` fail (see above).
- `dist/` is stale and still carries `scripts/Install-Keeper.ps1` +
  `Install-Executor.ps1` that are absent from the working tree; packaging needs a
  decision (ignore it for now; it is in `.gitignore`).
- Extra roots are refused when they contain the sandbox directory or name a whole
  drive — a root containing `.dsh\sandbox` would let the confined process rewrite
  its own policy and erase its audit trail.
- No GC for stale `mcphubsandbox_*` profile folders from the old per-run identity.

## Operations notes

- Toggling `disabled` in the profile patch usually applies in seconds, but the
  Host half does **not** hot-reload on an `index.js` edit: the previously imported
  module keeps serving. Treat the toggle as the reload switch.
- **An edit that leaves `index.js` syntactically broken during a reload strands
  the plugin unloaded** (routes 404) until DSH restarts; the patch value alone
  does not recover it. Syntax-check before toggling.
- `sandbox.json` must stay BOM-less UTF-8.
- A sandboxed shell cannot stop its own supervisor and cannot raise UAC; deploy
  or elevate from a shell outside the sandbox.
- The sandbox hides `%USERPROFILE%\.dsh\dsh-runtimes` and `.dsh\profiles`; the
  bundled Node (`node --check`) is only reachable unconfined.
- UAC: the user approved the on-demand keeper elevation once; protection then
  starts with a visible console window as designed.

## Do not

- Do not close/restart DSH; ask the user.
- Do not type Chinese literals into `pwsh` commands for profile paths; they get
  mangled — resolve through `$env:USERPROFILE` or use file tools.
- Do not read `docs/archive/**` or extracted DSH client sources unless needed.
