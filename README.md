# DSH Sandbox Plugin

Complete DSH sandbox project: a thin Host + Client plugin at the repository root
and the Windows AppContainer executor under `executor/`.

```text
.
├─ index.js / client.js / package.json   DSH plugin
├─ executor/                              C# executor
├─ mcp-hub-extension/                     optional MCP Hub installer helper
├─ docs/                                  current notes (archive/ = cold storage)
└─ dist/                                  packaged plugin ZIP
```

Read `AGENTS.md` first for the context budget, then `MEMORY.md` and
`HANDOVER.md`. Do not load `docs/archive/` for routine work.

The plugin is independent of MCP Hub. It only needs:

- the executor at `%UserProfile%\.dsh\sandbox\executor`, or
  `MCPHUB_SANDBOX_EXECUTOR`;
- the sidecar config at `%UserProfile%\.dsh\sandbox\sandbox.json`;
- for private-desktop isolation, the elevated keeper task.

MCP Hub is optional. An MCP Hub installer/controller UI exists in this
repository but is **not finished and is not included in the Git release
package**. The plugin works without MCP Hub.

## Composer control, header badge, settings page and floating console

The Client half adds four surfaces:

- a **round shield button** in the composer tool row (`conversation.input.left`);
- a **sandbox badge** in the conversation header
  (`conversation.session.header.utilities`) with a state dot;
- a **draggable floating console** (`shell.overlay`): opened by the badge or the
  composer button, moved by its title bar, position remembered in
  `localStorage['dshsb.console.pos']`, closed by × or Escape;
- the **沙箱 settings page** (`settings.section` + icon) with the full picture.

The console and the page render the same data and actions; the console is the
in-session view, the page is the complete one.

### Styling

The stylesheet is rendered as a `<style>` React element inside each surface
instead of being pushed through a loader-provided `styles` global. Relying on
that global failed silently: when it is absent the guard skipped the injection
and every surface arrived as unstyled text.

### What starts automatically, and what does not

Everything except screen protection is active as soon as the plugin loads:
AppContainer execution, the workspace scope, extra roots, the keyword policy and
the audit trail. **Screen protection is manual**: the console and the page both
carry a `启动防护` button that starts the keeper task and waits for the private
WindowStation to report ACTIVE. The default config keeps
`AllowDesktopInteraction = true` so a fresh install never silently takes over the
user's desktop.

### Sections

- **运行状态** — state word (protected / degraded / offline / off), one line of
  explanation, executor warnings, and three metrics (commands this run,
  out-of-scope records, extra roots).
- **屏幕防护** — requested / active / keeper installed / keeper running, plus the
  start-stop control.
- **允许访问的目录** — the working directory as a read-only row, extra roots as
  removable rows, an input to add one. Roots that contain the sandbox directory
  (and therefore `sandbox.json` plus the audit trail) or that name a whole drive
  are refused with an explicit error.
- **越权记录** — timestamps, command excerpts, outside paths and a kind badge,
  labelled as inferred from command lines rather than kernel-confirmed denials.
  The section header carries **导出** (downloads the JSONL ledger as
  `sandbox-audit-<timestamp>.jsonl`) and **清除** (two-step confirm; empties the
  ring and deletes the file). Stored commands are capped at 500 characters.
- **拦截关键词** — the `BlockedTools` list, editable as chips. Ships **empty**:
  the filter is a coarse substring match on the tool name and the plaintext
  command, useful as a user-owned convenience, not as a security boundary.
  Directory and desktop isolation are enforced by the kernel and do not depend
  on it.
- **运行信息** — executor path, config path, network posture, refresh, open config.

The audit trail lives at `%UserProfile%\.dsh\sandbox\audit\audit.jsonl`
(JSON Lines, 2 MB rotation). The AppContainer SID is never granted that
directory, so a confined process cannot rewrite or erase its own record.

## Verified through the Host path (2026-12-13)

```text
plugin                      active; pwsh runs inside the AppContainer
in-sandbox USERPROFILE      %UserProfile%\.dsh\sandbox\runtime\<session>\profile
first ExecuteTool           0.8 s   (39.7 s before the stable-identity fix)
PATH ACL warm-up            0.5 s   (41 s before the grant-skip fix)
step1 / step2 / step3       4 PASS / 6 PASS / 6 PASS  (2.3 / 3.6 / 4.8 s)
Health                      degraded=false, DesktopIsolation=ACTIVE
toolchain inside sandbox    python 3.10 + pip, git 2.55, dotnet 8, java 22
profile read from sandbox   access denied (workspace writes still allowed)
```

Desktop probe through the installed plugin:

```text
GetDC=-2097078719 error=0
BitBlt=False Pixel=0x00000000
OpenInputDesktop=0 error=1
DESKTOP_DENIED
```

> The UI itself must be checked after the DSH restart that loads the Client
> half; Host-side registration alone does not prove the rendered control.

## Config

`cordis.patch.yml` supplies:

- `executorPath` — empty means auto-discovery;
- `pipeName` — default `MCPHubSandboxExecutor`;
- `autoStart` — start the executor when the pipe is absent;
- `shellPath` — default `powershell.exe`;
- `interceptTools` — default `["pwsh"]`.

Policy is edited in `%UserProfile%\.dsh\sandbox\sandbox.json` or through the
composer control. The plugin has no config-writing tool.

| Field | Meaning |
|---|---|
| `EnforceSandbox` | false runs commands without AppContainer confinement |
| `AllowDesktopInteraction` | false uses the private WindowStation when configured |
| `PrivateWindowStation` | private WindowStation name; empty = default desktop |
| `PythonRedirects` | redirect pip/python caches and `PYTHONPATH` |
| `EnableNetwork` | enable the loopback proxy and `internetClient` |
| `BlockedTools` | keyword match against the command line (weak filter) |
| `ExecutionTimeoutMs` | executor upper timeout; request timeout is clamped to it |

## Behavior

- `pwsh` foreground calls are forwarded with the session cwd and command.
- `run_in_background` and per-call `sandbox_permissions` are rejected.
- Nonzero exits are returned as normal results with `[exit code: N]`.
- If the executor or keeper is unavailable, the tool fails closed with
  `SANDBOX_UNAVAILABLE`.
- `Ping` returns a `Health` object; the composer control surfaces
  `Degraded`/`Warning` when desktop isolation is inactive.
- One stable AppContainer identity (`MCPHubSandbox`) is reused across executor
  runs, so the container profile and the ACL grants applied for a workspace
  survive DSH sessions.
- The keeper task holds no triggers: it is started on demand when the user
  switches screen protection on, and releases itself (and the WindowStation) as
  soon as protection is switched off. The provisioner is a `WinExe`, so no
  console window appears; every start/exit is written to
  `%UserProfile%\.dsh\sandbox\logs\keeper.log`.

## Known limitations

- Only `pwsh` is intercepted; DSH `read`/`write`/`glob` are outside the sandbox.
- Inside the sandbox, `Remove-Item` and `cmd /c del` fail with access denied even
  though the ACL grants the sandbox SID full control and `[IO.File]::Delete()`
  succeeds on the same file. Use the .NET delete APIs from a sandboxed shell;
  `dotnet build` and other .NET-based tooling are unaffected.
- `BlockedTools` is a keyword filter, not a security boundary.
- `PrivateWindowStation` requires the elevated keeper; without it the executor
  fails closed and `Health` reports `UNAVAILABLE`.
- A toolchain installed where `ALL APPLICATION PACKAGES` has no read/execute
  grant (user-profile paths, other drives) fails inside the sandbox until an
  elevated run grants it. Program Files installs normally work as-is.
- ~48 stale `mcphubsandbox_*` folders under `%LOCALAPPDATA%\Packages` are left
  over from the old per-run identity; no GC command exists yet.
- `dist\` predates the current keeper/executor code and carries `scripts\`
  helpers that are not in the working tree.
- The composer/keeper UI changes require a DSH restart to load the Client half.
- MCP Hub integration is optional and incomplete.

## MCP Hub extension

`mcp-hub-extension/Install.ps1` is optional and must be run elevated. It copies
the executor/provisioner, sets `PrivateWindowStation`, and registers the
self-healing keeper scheduled task (`MCPHubSandboxKeeper`). This package does not
include the MCP Hub application or its controller source.

## Tests

Re-run 2026-12-13 on this machine (all three bind the same pipe, so run serially):

- Step 1: 4 PASS — 2.3 s
- Step 2: 6 PASS — 3.6 s (includes a real `ExecuteTool` run)
- Step 3: 6 PASS — 4.8 s
- MCP Hub: e2e 36 + pipe 80 + legacy 32 (historical, last run before the move).

## License

MIT. See `LICENSE`.
