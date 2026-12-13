# DSH Sandbox Plugin

**English** | [中文](README.zh.md)

A DSH Host + Client plugin that routes `pwsh` tool calls through a Windows
AppContainer executor, with scoped filesystem access, an auditable ledger,
on-demand desktop isolation, and two UI surfaces.

The plugin works **without MCP Hub**. The optional helper under
`mcp-hub-extension/` only installs and updates the binary layout.

## Layout

```text
.
├─ index.js / client.js / package.json   DSH plugin (Host + Client)
├─ executor/                              C# AppContainer executor
├─ mcp-hub-extension/                     optional installer helper
├─ docs/                                  design notes (archive/ = cold storage)
└─ dist/                                  packaged plugin ZIP (not tracked)
```

Contributor context lives in `AGENTS.md`, then `MEMORY.md` and `HANDOVER.md`.

## Requirements

- Windows 10/11, .NET 8 runtime.
- The executor installed at `%UserProfile%\.dsh\sandbox\executor`
  (or point `MCPHUB_SANDBOX_EXECUTOR` at it).
- A sidecar config at `%UserProfile%\.dsh\sandbox\sandbox.json`.
- **No administrator rights** for the sandbox itself. Elevation is requested
  only when you switch desktop protection on, and only for that one process.

## Install

### From DSH, in one step

Open the **Plugins** page and enter this spec where it asks for a package or
URL:

```text
github:dsdwae/dsh-sandbox-plugin
```

That is all. The package ships prebuilt executor binaries under
`bundle/executor`; on load the plugin copies whatever is missing into
`%UserProfile%\.dsh\sandbox\executor` and connects. No build step and no
installer run are needed.

A **bare package name will not resolve**: this plugin is not published to the npm
registry, so `dsh-sandbox-plugin` alone has nothing to download. Use the GitHub
spec above, or a full `https://github.com/dsdwae/dsh-sandbox-plugin` URL.

### From a local checkout

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\mcp-hub-extension\Install.ps1
```

The script copies the executor and the keeper binary into the user profile and
brings `sandbox.json` up to date. Running it elevated is only needed to remove a
legacy scheduled task from an older installation.

## What is enforced, and by what

Three independent layers. They are not interchangeable.

| Layer | Mechanism | Strength | Default |
|---|---|---|---|
| Filesystem scope | AppContainer token + ACL grants (kernel) | strong; programs cannot bypass it | on |
| Desktop / screen isolation | private WindowStation held by an elevated keeper | strong | **off** |
| Keyword policy | substring match on tool name and plaintext command | weak; a convenience filter | empty |

**Filesystem scope.** Commands run under an AppContainer SID. The executor
grants only the working directory, configured extra roots, its own runtime and
profile directories, the directories on `PATH` (read/execute), and the program
file. Everything else is denied for reads *and* writes, whatever language the
command uses: Python `open()` on an outside path fails exactly like PowerShell.

**Desktop isolation.** A private WindowStation, held by an elevated process,
becomes the child's desktop. Screen capture and input then fail inside the
sandbox (`BitBlt=False`, `OpenInputDesktop=0`, `DESKTOP_DENIED`). It is off until
you switch it on.

**Keyword policy.** `BlockedTools` matches the tool name and the plaintext
command. It ships empty and is yours to edit. It is a convenience filter, not a
security boundary: it can be evaded by spelling, and broad keywords produce false
positives (a path containing `screenshots` once blocked a legitimate command).

**Audit.** Observational, not enforcement. It records command lines that
reference absolute paths outside the workspace (`outside-path`) and policy hits
(`blocked-tool`). It is inferred from command text, not a kernel denial log.

## UI surfaces

- **Settings page** — Settings → Sandbox: status, screen protection, allowed
  directories, keyword policy, audit ledger, runtime information.
- **Floating console** — a draggable panel over the conversation, opened from the
  header badge or the composer shield button, position remembered per user. Close
  it with × or Escape.
- **Header badge** — a state dot plus the label in the conversation header.
- **Composer button** — a round shield in the composer tool row.

The UI currently ships Chinese labels; the section names above are translations.

### What starts by itself

Everything except screen protection starts with the plugin: AppContainer
execution, workspace scope, extra roots, the keyword policy, and the audit
ledger. Screen protection is a deliberate act:

1. Click **Start protection**.
2. Windows shows **one UAC prompt**.
3. A console window opens and stays open — it holds the private desktop. It says
   in English that protection is active and that the window must stay open.
4. Click **Stop protection** (or close that window) to release the desktop. The
   keeper notices within about two seconds and closes itself.

The keeper is **not** a scheduled task: nothing elevated runs while protection is
off, and no process is left behind.

## Allowed directories

The working directory is always granted. You can add extra roots in the panel;
each is granted read/write on the next command. Roots are refused when they would
contain the sandbox directory itself (that would let a confined process rewrite
`sandbox.json` and erase its own audit trail) or when they name a whole drive.

## Audit ledger

- File: `%UserProfile%\.dsh\sandbox\audit\audit.jsonl` (JSON Lines, 2 MB
  rotation, 200-entry in-memory ring).
- Stored commands are capped at 500 characters.
- **Export** downloads the ledger as `sandbox-audit-<timestamp>.jsonl`.
- **Clear** empties the ring and deletes the file, behind a two-step confirm.
- The AppContainer SID is never granted the audit directory, so a confined
  process cannot edit or erase its own record.

## Config

`cordis.patch.yml` supplies the plugin wiring:

- `executorPath` — empty means auto-discovery;
- `pipeName` — default `MCPHubSandboxExecutor`;
- `autoStart` — start the executor when the pipe is absent;
- `shellPath` — default `powershell.exe`;
- `interceptTools` — default `["pwsh"]`.

Policy lives in `%UserProfile%\.dsh\sandbox\sandbox.json` and is edited from the
panel or by hand; the executor hot-reloads it.

| Field | Meaning |
|---|---|
| `EnforceSandbox` | `false` runs commands without AppContainer confinement |
| `AllowDesktopInteraction` | `false` requests the private WindowStation; `true` means protection off |
| `PrivateWindowStation` | window station name used when protection is on |
| `ExtraRoots` | additional writable directories outside the working directory |
| `BlockedTools` | keyword list matched against tool name and command text; empty by default |
| `PythonRedirects` | redirect pip/python caches and `PYTHONPATH` into the sandbox profile |
| `EnableNetwork` | enable the loopback proxy and `internetClient` capability |
| `ExecutionTimeoutMs` | executor upper timeout; request timeouts are clamped to it |

## Behavior

- `pwsh` foreground calls are forwarded with the session cwd and command.
- `run_in_background` and per-call `sandbox_permissions` are rejected.
- Nonzero exits are normal results, reported with `[exit code: N]`.
- If the executor is unreachable the call fails closed with `SANDBOX_UNAVAILABLE`.
  A missing keeper only matters when desktop protection is switched on.
- One stable AppContainer identity (`MCPHubSandbox`) is reused across runs, so the
  container profile and the ACL grants applied to a workspace survive sessions.
- Only one executor runs per user session; a second instance exits immediately.
- Status reads use their own short-lived pipe connection, so a poll never queues
  behind a running command.

## Verification

Measured on the author's machine, 2026-12-13:

```text
plugin                      active; pwsh runs inside the AppContainer
in-sandbox USERPROFILE      %UserProfile%\.dsh\sandbox\runtime\<session>\profile
first ExecuteTool           0.8 s   (39.7 s before the stable-identity fix)
PATH ACL warm-up            0.5 s   (41 s before the grant-skip fix)
step1 / step2 / step3       4 PASS / 6 PASS / 6 PASS
toolchain inside sandbox    python 3.10 + pip, git 2.55, dotnet 8, java 22
profile read from sandbox   access denied (workspace writes still allowed)
desktop probe in sandbox    BitBlt=False, OpenInputDesktop=0, DESKTOP_DENIED
```

The executor tests bind one pipe name, so run them serially with the plugin
disabled:

```powershell
dotnet build .\executor\MCPHub.SandboxExecutor.csproj -c Debug
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step1-hot-reload.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step2-pipe.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File .\executor\tests\step3-sandbox.ps1
```

## Known limitations

- Only `pwsh` is intercepted. DSH's own file tools (`read`, `write`, `edit`,
  `glob`, `grep`) run in the Host process, outside the sandbox, and can reach
  anything the user can. This is the largest remaining gap.
- Inside the sandbox, `Remove-Item` and `cmd /c del` fail with access denied even
  though the ACL grants full control and `[IO.File]::Delete()` succeeds on the
  same file. Use the .NET delete APIs from a sandboxed shell; `dotnet build` and
  other .NET tooling are unaffected.
- Windows system directories grant `ALL APPLICATION PACKAGES` read access, so the
  sandbox can read them. That is a Windows default, not a sandbox hole.
- A toolchain installed where no such grant exists (user-profile paths, other
  drives) fails inside the sandbox until an elevated run grants access.
- Stale `mcphubsandbox_*` folders from an older per-run identity are still under
  `%LOCALAPPDATA%\Packages`; there is no cleanup command yet.
- The Client half requires a DSH restart or plugin reload to pick up changes.

## License

MIT. See [LICENSE](LICENSE).
