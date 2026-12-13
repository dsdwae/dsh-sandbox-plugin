# dsh-sandbox-plugin — agent context

This repository is the complete DSH sandbox project: the DSH Host+Client
plugin at the root, and the Windows executor under `executor/`.

## Context budget

Read only what the task needs, in this order:

1. `README.md` — project layout, build, install.
2. `MEMORY.md` — current state and known limitations.
3. `HANDOVER.md` — exact commands and next steps.

Do **not** read these unless a concrete task names a file:

- `docs/archive/**` — old review, detailed memory, DSH client-source extracts
- `docs/inbox/**` — original task descriptions
- `dist/**` — packaged ZIPs/staging copies
- `executor/backup/**`, `executor/bin/**`, `executor/obj/**`,
  `executor/build/**`
- `review/**` if present

Keep the root docs short. Move long histories to `docs/archive/` instead of
expanding the root files.

## Project layout

```text
.
├─ package.json / index.js / client.js   DSH plugin (Host + Client)
├─ cordis.patch.yml                      DSH profile patch
├─ locale/ icon.svg LICENSE
├─ executor/                             C# AppContainer executor
├─ mcp-hub-extension/                    optional MCP Hub installer helper
├─ docs/                                 current notes; archive/ is cold storage
└─ dist/                                 packaged plugin ZIP
```

## Current destination

- Project: `E:\ink\dsh-sandbox-plugin`
- Installed profile link: `C:\Users\dsdwae\.dsh\profiles\desktop\node_modules\@local\mcp-hub-sandbox`
  → `E:\ink\dsh-sandbox-plugin`
- Runtime data: `C:\Users\dsdwae\.dsh\sandbox`
- This project no longer lives in the MCP Hub workspace.

## Working rules

- Do not close/restart DSH; the user restarts it.
- The Client half requires a DSH restart after changes.
- Keep plugin UI on DSH theme tokens; do not read another plugin's DOM.
- The private WindowStation keeper is a known reliability issue.
