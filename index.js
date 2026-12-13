import { spawn } from 'node:child_process'
import { randomUUID } from 'node:crypto'
import fs from 'node:fs'
import net from 'node:net'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

export const name = 'mcp-hub-sandbox'
export const inject = ['tools', 'workingDirectory']

const DEFAULTS = {
  pipeName: 'MCPHubSandboxExecutor',
  autoStart: true,
  shellPath: 'powershell.exe',
  interceptTools: ['pwsh'],
  requestTimeoutMs: 310000,
}

export function apply(ctx, config = {}) {
  const settings = normalizeConfig(config)
  const client = new ExecutorClient(settings)
  // Provision the executor before anything tries to connect, so installing the
  // package is enough to get a working sandbox.
  ensureExecutorInstalled()
  // The settings page shows the working directory before any command has run.
  if (!observedWorkingDirectory && ctx.workingDirectory?.defaultDirectory)
    observedWorkingDirectory = ctx.workingDirectory.defaultDirectory

  const handler = async (exec, next) => {
    if (!settings.interceptTools.includes(exec.name)) return next()
    const args = parseArguments(exec.arguments)
    if (args === undefined || typeof args.command !== 'string' || args.command.length === 0)
      return next()
    if (args.run_in_background === true)
      return failure('BACKGROUND_UNSUPPORTED', 'Sandboxed pwsh does not support run_in_background; run the command in the foreground.')
    if (args.sandbox_permissions !== undefined)
      return failure('ESCALATION_UNSUPPORTED', 'The sandbox plugin does not allow per-call sandbox escalation.')

    try {
      const base = await resolveWorkingDirectory(ctx, exec)
      const workdir = resolveWorkdir(base, args.workdir)
      observedWorkingDirectory = workdir
      const command = buildPowerShellCommand(settings.shellPath, workdir, args.command)
      const requestedTimeout = typeof args.timeoutMs === 'number' && args.timeoutMs > 0
        ? args.timeoutMs
        : settings.requestTimeoutMs
      const requestTimeoutMs = Math.max(1000, Math.min(requestedTimeout, settings.requestTimeoutMs) - 10000)
      const response = await client.request('ExecuteTool', {
        SessionId: exec.agent?.id ?? '',
        WorkingDirectory: workdir,
        CommandLine: command,
        // The real command is inside the -EncodedCommand blob above, so the
        // executor cannot see any path from CommandLine. Hand it the plaintext
        // for the audit scan (and for the ledger's readable "command" column).
        AuditCommand: args.command,
        EnvironmentVariables: {},
        ToolName: exec.name,
        TimeoutMs: requestTimeoutMs,
      }, exec.signal)
      runtimeStats.commands += 1
      runtimeStats.lastCommandAt = new Date().toISOString()

      if (!response || response.Success !== true) {
        const error = response?.Error
        return failure(error?.Code ?? 'SANDBOX_FAILED', error?.Message ?? 'Sandbox executor rejected the command.')
      }
      const result = response.Result ?? {}
      const stdout = String(result.StdOut ?? '')
      const stderr = String(result.StdErr ?? '')
      const exitCode = Number(result.ExitCode ?? -1)
      const timedOut = Boolean(result.TimedOut)
      const timeoutMs = typeof args.timeoutMs === 'number' && args.timeoutMs > 0
        ? args.timeoutMs
        : settings.requestTimeoutMs
      const text = formatResult(result)
      return {
        isError: false,
        value: {
          kind: 'foreground',
          cwd: workdir,
          exitCode,
          signal: null,
          timedOut,
          aborted: false,
          timeoutMs,
          stdout: { text: stdout, truncated: false },
          stderr: { text: stderr, truncated: false },
          sandbox: { mode: 'appcontainer', denied: false, enforcement: 'appcontainer' },
        },
        content: [{ type: 'text', text }],
      }
    } catch (error) {
      return failure('SANDBOX_UNAVAILABLE', error instanceof Error ? error.message : String(error))
    }
  }

  ctx.effect(() => {
    const off = ctx.on('tools/execute', handler)
    return () => {
      off?.()
      client.dispose()
    }
  })

  // Bring the executor up as soon as the plugin is active, so the composer and
  // header surfaces report the truth before the first command arrives and the
  // first command does not pay for the connection.
  void client.request('Ping', {}, AbortSignal.timeout(5000)).catch(() => {})

  ctx.inject(['webServer'], (webCtx) => {
    const server = webCtx.webServer
    ctx.effect(() => registerSandboxRoutes(server, client, settings))
  })
}

const SANDBOX_ROUTE = '/plugins/dsh-sandbox'
const DSH_SANDBOX_DIR = path.join(process.env.DSH_HOME || path.join(os.homedir(), '.dsh'), 'sandbox')
const SANDBOX_CONFIG_PATH = path.join(DSH_SANDBOX_DIR, 'sandbox.json')
const DEFAULT_CONFIG = {
  EnforceSandbox: true,
  // Screen protection is not started automatically: it needs the elevated
  // keeper and a private WindowStation, so the user starts it from the settings
  // page. Everything else (AppContainer confinement, workspace scope, audit) is
  // active as soon as the plugin is.
  AllowDesktopInteraction: true,
  // Keyword policy ships empty and is user-owned: the list is a coarse substring
  // filter, not a security boundary, and default entries only produced false
  // positives (a path containing "screenshots" blocked a legitimate command).
  BlockedTools: [],
  PythonRedirects: true,
  EnableNetwork: true,
  PrivateWindowStation: '',
  ExecutionTimeoutMs: 300000,
  ExtraRoots: [],
}
const SANDBOX_AUDIT_PATH = path.join(DSH_SANDBOX_DIR, 'audit', 'audit.jsonl')
// The published package carries prebuilt binaries so that installing the plugin
// from a spec is enough: no build step, no separate installer run.
const PACKAGE_DIR = path.dirname(fileURLToPath(import.meta.url))
const BUNDLED_EXECUTOR_DIR = path.join(PACKAGE_DIR, 'bundle', 'executor')
const EXECUTOR_FILES = [
  'MCPHub.SandboxExecutor.exe',
  'MCPHub.SandboxExecutor.dll',
  'MCPHub.SandboxExecutor.deps.json',
  'MCPHub.SandboxExecutor.runtimeconfig.json',
  'MCPHub.WindowStationProvisioner.exe',
  'MCPHub.WindowStationProvisioner.dll',
  'MCPHub.WindowStationProvisioner.deps.json',
  'MCPHub.WindowStationProvisioner.runtimeconfig.json',
]

/**
 * Copies the bundled executor into the user's sandbox directory when it is
 * missing. This is what makes `plugin_manager install_bundle <spec>` sufficient:
 * the plugin starts, notices there is no executor, provisions it, and connects.
 * Existing files are never overwritten, so a newer install (or a local build)
 * is left alone.
 */
export function ensureExecutorInstalled(targetDir = path.join(DSH_SANDBOX_DIR, 'executor')) {
  try {
    if (!fs.existsSync(BUNDLED_EXECUTOR_DIR)) {
      return { installed: false, reason: 'no bundled executor in this package', targetDir }
    }
    const missing = EXECUTOR_FILES.filter((name) => !fs.existsSync(path.join(targetDir, name)))
    if (missing.length === 0) return { installed: false, reason: 'already present', targetDir }
    fs.mkdirSync(targetDir, { recursive: true })
    const copied = []
    for (const name of missing) {
      const source = path.join(BUNDLED_EXECUTOR_DIR, name)
      if (!fs.existsSync(source)) continue
      fs.copyFileSync(source, path.join(targetDir, name))
      copied.push(name)
    }
    return { installed: copied.length > 0, copied, targetDir }
  } catch (error) {
    return {
      installed: false,
      reason: error instanceof Error ? error.message : String(error),
      targetDir,
    }
  }
}
// Last working directory a pwsh call asked for; the settings page shows it as
// the root the sandbox already grants, and extra roots are everything else.
let observedWorkingDirectory = null
// Counters for the status surfaces (header badge, settings console).
const runtimeStats = { commands: 0, lastCommandAt: null, since: Date.now() }

function registerSandboxRoutes(server, client, settings) {
  const disposers = [
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/state`,
      handler: async (req, res) => {
        if (req.method !== 'GET' && req.method !== 'HEAD') {
          sendJson(res, 405, { error: 'GET only' })
          return
        }
        try {
          const state = await readSandboxState(client, settings)
          sendJson(res, 200, state)
        } catch (error) {
          sendJson(res, 500, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/config`,
      handler: async (req, res) => {
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: 'POST only' })
          return
        }
        try {
          const patch = await readJsonBody(req)
          const next = await updateSandboxConfig(patch)
          const state = await readSandboxState(client, settings)
          sendJson(res, 200, { ...state, config: next })
        } catch (error) {
          sendJson(res, 400, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/open-config`,
      handler: async (req, res) => {
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: 'POST only' })
          return
        }
        try {
          if (!fs.existsSync(SANDBOX_CONFIG_PATH)) await updateSandboxConfig({})
          const child = spawn('notepad.exe', [SANDBOX_CONFIG_PATH], {
            detached: true,
            stdio: 'ignore',
            windowsHide: false,
          })
          child.unref()
          sendJson(res, 200, { ok: true, path: SANDBOX_CONFIG_PATH })
        } catch (error) {
          sendJson(res, 500, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/desktop`,
      handler: async (req, res) => {
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: 'POST only' })
          return
        }
        try {
          const body = await readJsonBody(req)
          const action = body?.action === 'stop' ? 'stop' : 'start'
          if (action === 'start') {
            const current = await readSandboxConfig()
            const station = current.PrivateWindowStation || 'MCPHubSandbox'
            await updateSandboxConfig({ allowDesktopInteraction: false, privateWindowStation: station })
            if (!keeperAvailable()) {
              const state = await readSandboxState(client, settings)
              sendJson(res, 200, {
                ...state,
                keeper: { ok: false, message: '守护程序缺失，请重新运行安装脚本。' },
              })
              return
            }
            const pre = await readSandboxState(client, settings, { skipAudit: true })
            let keeper = { ok: true, message: 'already running' }
            // One UAC prompt per activation; nothing runs before this call.
            if (!pre.desktop.keeperRunning) keeper = await startKeeperProcess(station)
            for (let attempt = 0; attempt < 30; attempt += 1) {
              const probe = await readSandboxState(client, settings, { skipAudit: true })
              if (probe.desktop.active) break
              await delay(1000)
            }
            const state = await readSandboxState(client, settings)
            sendJson(res, 200, { ...state, keeper })
            return
          }
          await updateSandboxConfig({ allowDesktopInteraction: true })
          // The keeper polls the config and closes its own window within ~2s;
          // wait for that instead of killing an elevated process we do not own.
          for (let attempt = 0; attempt < 12; attempt += 1) {
            const probe = await readSandboxState(client, settings, { skipAudit: true })
            if (!probe.desktop.keeperRunning) break
            await delay(500)
          }
          const state = await readSandboxState(client, settings)
          sendJson(res, 200, state)
        } catch (error) {
          sendJson(res, 400, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/audit/export`,
      handler: async (req, res) => {
        if (req.method !== 'GET' && req.method !== 'HEAD') {
          sendJson(res, 405, { error: 'GET only' })
          return
        }
        try {
          let body = ''
          try {
            body = await fs.promises.readFile(SANDBOX_AUDIT_PATH, 'utf8')
          } catch (error) {
            if (error?.code !== 'ENOENT') throw error
          }
          // Fall back to the executor's in-memory ring when the file is absent
          // (fresh install, already rotated, or cleared this session).
          if (!body.trim()) {
            const audit = await readAudit(client)
            body = (audit.entries || [])
              .map((entry) => JSON.stringify({
                At: entry.at,
                SessionId: entry.sessionId,
                ToolName: entry.toolName,
                Command: entry.command,
                Kind: entry.kind,
                Paths: entry.paths,
              }))
              .join('\n')
            if (body) body += '\n'
          }
          const stamp = new Date().toISOString().replace(/[:.]/gu, '-')
          res.statusCode = 200
          res.setHeader('Content-Type', 'application/x-ndjson; charset=utf-8')
          res.setHeader('Content-Disposition', `attachment; filename="sandbox-audit-${stamp}.jsonl"`)
          res.setHeader('Cache-Control', 'no-store')
          res.end(body)
        } catch (error) {
          sendJson(res, 500, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
    server.register({
      kind: 'exact',
      path: `${SANDBOX_ROUTE}/audit/clear`,
      handler: async (req, res) => {
        if (req.method !== 'POST') {
          sendJson(res, 405, { error: 'POST only' })
          return
        }
        try {
          // Control operation: use a dedicated connection. The shared socket is
          // held by whatever command is currently running, and a clear request
          // queued behind it would just time out.
          const response = await client.requestIsolated('ClearAudit', {}, 8000)
          const cleared = response?.Success === true && response.Result?.Cleared === true
          if (cleared) {
            try { await fs.promises.rm(SANDBOX_AUDIT_PATH, { force: true }) } catch { /* already gone */ }
          }
          const state = await readSandboxState(client, settings)
          sendJson(res, cleared ? 200 : 500, {
            ...state,
            cleared,
            ...(cleared ? {} : { error: response?.Error?.Message ?? 'executor did not clear the ledger' }),
          })
        } catch (error) {
          sendJson(res, 500, { error: error instanceof Error ? error.message : String(error) })
        }
      },
    }),
  ]
  return () => {
    for (const dispose of disposers) {
      try { dispose() } catch { /* already disposed */ }
    }
  }
}

/**
 * Read-only status calls get one retry on a fresh connection: a cached socket
 * can outlive the executor it was opened against, and a status surface must not
 * report "offline" just because of a stale handle. Never use this for
 * ExecuteTool — a retried command could run twice.
 */
async function requestReadWithRetry(client, action, payload, timeoutMs) {
  let lastError
  for (let attempt = 0; attempt < 2; attempt += 1) {
    try {
      return await client.requestIsolated(action, payload, timeoutMs)
    } catch (error) {
      lastError = error
    }
  }
  throw lastError
}

async function readSandboxState(client, settings, options = {}) {
  const config = await readSandboxConfig()
  let health = null
  let online = false
  try {
    const pong = await requestReadWithRetry(client, 'Ping', {}, 4000)
    online = pong?.Success === true
    health = pong?.Result?.Health ?? null
  } catch {
    online = false
  }

  const sandboxOn = config.EnforceSandbox !== false
  const desktopRequested = !config.AllowDesktopInteraction && Boolean(config.PrivateWindowStation)
  // The executor reports ACTIVE whenever the private WindowStation exists (the
  // keeper holds it), which stays true after the user switches protection off.
  // Protection is only in effect when it is both requested and available.
  const desktopActive = desktopRequested && health?.DesktopIsolation === 'ACTIVE'
  // Degraded is about the sandbox, not about screen protection. Desktop
  // isolation is now a manual opt-in, so an inactive WindowStation must not
  // make an otherwise healthy plugin look broken.
  const degraded = !sandboxOn || !online || (desktopRequested && !desktopActive)
  const keeperInstalled = keeperAvailable()
  const desktopWarning = !desktopRequested || desktopActive
    ? null
    : keeperInstalled === false
      ? '守护程序缺失：重新运行安装脚本后即可启动屏幕防护。'
      : '屏幕防护未运行；点“启动防护”会请求一次管理员授权，并打开一个需要保持的窗口。'
  const audit = options.skipAudit ? null : await readAudit(client)

  return {
    config,
    configPath: SANDBOX_CONFIG_PATH,
    executorPath: settings.executorPath || path.join(DSH_SANDBOX_DIR, 'executor', 'MCPHub.SandboxExecutor.exe'),
    online,
    degraded,
    health,
    sandboxOn,
    roots: {
      working: observedWorkingDirectory,
      extra: Array.isArray(config.ExtraRoots) ? config.ExtraRoots : [],
    },
    desktop: {
      requested: desktopRequested,
      active: desktopActive,
      keeperInstalled,
      // The keeper is running when the WindowStation it holds still exists,
      // whether or not the user has protection switched on.
      keeperRunning: health?.WindowStationAvailable === true,
      warning: desktopWarning,
    },
    stats: {
      commands: runtimeStats.commands,
      lastCommandAt: runtimeStats.lastCommandAt,
      since: new Date(runtimeStats.since).toISOString(),
    },
    // Omitted entirely when the caller skipped the audit read, so a caller that
    // replaces its state keeps whatever it already had.
    ...(audit ? { audit } : {}),
  }
}

/** The keeper binary is shipped next to the executor; no scheduled task involved. */
function keeperExecutable() {
  return path.join(DSH_SANDBOX_DIR, 'executor', 'MCPHub.WindowStationProvisioner.exe')
}

function keeperAvailable() {
  try {
    return fs.existsSync(keeperExecutable())
  } catch {
    return false
  }
}

/**
 * Starts the keeper with exactly one UAC prompt.
 *
 * Screen protection is a deliberate, visible act: the user clicks the button,
 * Windows asks for elevation, and the console window that opens says in English
 * that it must stay open. There is no scheduled task, so nothing elevated runs
 * unless this is called.
 */
function startKeeperProcess(station) {
  const exe = keeperExecutable()
  const trimmedStation = String(station || 'MCPHubSandbox').trim() || 'MCPHubSandbox'
  const script = [
    "$ErrorActionPreference='Stop'",
    `Start-Process -FilePath '${exe.replaceAll("'", "''")}' ` +
      `-ArgumentList '${trimmedStation.replaceAll("'", "''")} --keep' -Verb RunAs`,
  ].join('; ')
  return new Promise((resolve) => {
    let child
    try {
      child = spawn('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script], {
        windowsHide: true,
        stdio: 'ignore',
      })
    } catch (error) {
      resolve({ ok: false, message: error instanceof Error ? error.message : String(error) })
      return
    }
    const finish = (value) => {
      clearTimeout(timer)
      resolve(value)
    }
    // One minute: the UAC dialog can sit on screen while the user reads it.
    const timer = setTimeout(() => {
      try { child.kill() } catch { /* already gone */ }
      finish({ ok: false, message: 'elevation prompt did not complete within 60s' })
    }, 60_000)
    child.on('error', (error) => finish({ ok: false, message: error.message }))
    child.on('exit', (code) => finish({
      ok: code === 0,
      message: code === 0 ? '' : `elevation was cancelled or failed (exit ${code})`,
    }))
  })
}

async function readAudit(client) {
  try {
    const response = await requestReadWithRetry(client, 'GetAudit', { Limit: 40 }, 4000)
    if (response?.Success !== true) {
      return { entries: [], error: response?.Error?.Message ?? 'executor does not report an audit log yet' }
    }
    const raw = Array.isArray(response.Result?.Entries) ? response.Result.Entries : []
    // The pipe speaks PascalCase (same as Ping/GetConfig); the client half
    // consumes camelCase. Translate here so neither side has to guess the
    // other's casing.
    const entries = raw.map((entry) => {
      if (!entry || typeof entry !== 'object') return null
      const paths = entry.Paths ?? entry.paths
      return {
        at: entry.At ?? entry.at ?? null,
        kind: entry.Kind ?? entry.kind ?? '',
        command: entry.Command ?? entry.command ?? '',
        sessionId: entry.SessionId ?? entry.sessionId ?? '',
        toolName: entry.ToolName ?? entry.toolName ?? '',
        paths: Array.isArray(paths) ? paths : [],
      }
    }).filter(Boolean)
    return { entries }
  } catch (error) {
    return { entries: [], error: error instanceof Error ? error.message : String(error) }
  }
}

function normalizeKeywords(list) {
  if (!Array.isArray(list)) return []
  const seen = new Set()
  const keywords = []
  for (const entry of list) {
    if (typeof entry !== 'string') continue
    const value = entry.trim()
    if (!value) continue
    const key = value.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    keywords.push(value)
  }
  return keywords
}

function isSameOrInsidePath(child, parent) {
  const normalize = (value) => String(value ?? '')
    .replaceAll('/', '\\')
    .replace(/\\+$/u, '')
    .toLowerCase()
  const inner = normalize(child)
  const outer = normalize(parent)
  if (!inner || !outer) return false
  return inner === outer || inner.startsWith(`${outer}\\`)
}

function normalizeExtraRoots(list) {
  if (!Array.isArray(list)) return []
  const seen = new Set()
  const roots = []
  for (const entry of list) {
    if (typeof entry !== 'string') continue
    let value = entry.trim().replace(/^"+|"+$/gu, '')
    if (!value) continue
    if (!/^[A-Za-z]:[\\/]/u.test(value) && !value.startsWith('\\\\')) continue
    value = value.replace(/[\\/]+$/u, '')
    // A root that contains the sandbox directory would hand the confined
    // process write access to sandbox.json and the audit trail — it could then
    // rewrite its own policy and erase its own record. A whole drive has the
    // same effect. Both are refused rather than silently dropped.
    if (/^[A-Za-z]:$/u.test(value)) {
      throw new Error(`不能把整个驱动器授权给沙箱：${entry}`)
    }
    if (isSameOrInsidePath(DSH_SANDBOX_DIR, value)) {
      throw new Error(`该目录包含沙箱配置与审计文件，授权等于让沙箱改自己的策略：${entry}`)
    }
    const key = value.toLowerCase()
    if (seen.has(key)) continue
    seen.add(key)
    roots.push(value)
  }
  return roots
}

async function readSandboxConfig() {
  try {
    const text = await fs.promises.readFile(SANDBOX_CONFIG_PATH, 'utf8')
    // Windows PowerShell 5.1's `Set-Content -Encoding UTF8` writes a BOM, and
    // the installer used to rewrite sandbox.json that way. JSON.parse rejects a
    // leading BOM, which made every state read fail with HTTP 500.
    const value = JSON.parse(text.replace(/^\uFEFF/u, ''))
    return {
      ...DEFAULT_CONFIG,
      ...(value && typeof value === 'object' ? value : {}),
    }
  } catch (error) {
    if (error?.code === 'ENOENT') return { ...DEFAULT_CONFIG }
    throw error
  }
}

async function updateSandboxConfig(patch) {
  const current = await readSandboxConfig()
  const next = { ...current }
  if (typeof patch.enforceSandbox === 'boolean') next.EnforceSandbox = patch.enforceSandbox
  if (typeof patch.allowDesktopInteraction === 'boolean') next.AllowDesktopInteraction = patch.allowDesktopInteraction
  if (typeof patch.enableNetwork === 'boolean') next.EnableNetwork = patch.enableNetwork
  if (typeof patch.privateWindowStation === 'string') next.PrivateWindowStation = patch.privateWindowStation.trim()
  if (Array.isArray(patch.extraRoots)) next.ExtraRoots = normalizeExtraRoots(patch.extraRoots)
  if (Array.isArray(patch.blockedTools)) next.BlockedTools = normalizeKeywords(patch.blockedTools)
  // Keep the station name around when screen protection is switched off: the
  // name is configuration, AllowDesktopInteraction is the switch. Clearing it
  // used to force the installer to run again just to turn protection back on.
  if (!next.AllowDesktopInteraction && !next.PrivateWindowStation) next.PrivateWindowStation = 'MCPHubSandbox'
  await fs.promises.mkdir(DSH_SANDBOX_DIR, { recursive: true })
  const temp = `${SANDBOX_CONFIG_PATH}.tmp`
  await fs.promises.writeFile(temp, `${JSON.stringify(next, null, 2)}\n`, 'utf8')
  await fs.promises.rename(temp, SANDBOX_CONFIG_PATH)
  return next
}

function sendJson(res, status, value) {
  const body = JSON.stringify(value)
  res.statusCode = status
  res.setHeader('Content-Type', 'application/json; charset=utf-8')
  res.setHeader('Cache-Control', 'no-store')
  res.end(body)
}

function readJsonBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = []
    let size = 0
    req.on('data', (chunk) => {
      size += chunk.length
      if (size > 64 * 1024) {
        reject(new Error('request body too large'))
        req.destroy()
        return
      }
      chunks.push(chunk)
    })
    req.on('end', () => {
      try {
        resolve(JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}'))
      } catch (error) {
        reject(error)
      }
    })
    req.on('error', reject)
  })
}

function normalizeConfig(config) {
  const interceptTools = Array.isArray(config.interceptTools)
    ? config.interceptTools.filter((entry) => typeof entry === 'string')
    : DEFAULTS.interceptTools
  return {
    ...DEFAULTS,
    ...config,
    interceptTools: interceptTools.length > 0 ? interceptTools : DEFAULTS.interceptTools,
  }
}

function parseArguments(value) {
  if (value && typeof value === 'object') return value
  if (typeof value !== 'string') return undefined
  try {
    const parsed = JSON.parse(value)
    return parsed && typeof parsed === 'object' ? parsed : undefined
  } catch {
    return undefined
  }
}

async function resolveWorkingDirectory(ctx, exec) {
  const args = parseArguments(exec.arguments)
  if (typeof args?.workdir === 'string' && args.workdir.length > 0) {
    return path.resolve(ctx.workingDirectory?.defaultDirectory ?? process.cwd(), args.workdir)
  }
  if (exec.agent && ctx.workingDirectory?.ensure)
    return await ctx.workingDirectory.ensure(exec.agent, exec.signal)
  return ctx.workingDirectory?.defaultDirectory ?? process.cwd()
}

function resolveWorkdir(base, workdir) {
  if (typeof workdir !== 'string' || workdir.length === 0) return base
  return path.isAbsolute(workdir) ? path.resolve(workdir) : path.resolve(base, workdir)
}

function buildPowerShellCommand(shellPath, workdir, command) {
  const escapedCwd = String(workdir).replaceAll("'", "''")
  const prefix = [
    "$ProgressPreference='SilentlyContinue'",
    '[Console]::OutputEncoding=[System.Text.Encoding]::UTF8',
    `Set-Location -LiteralPath '${escapedCwd}'`,
    '',
  ].join('; ')
  const encoded = Buffer.from(prefix + command, 'utf16le').toString('base64')
  const shell = String(shellPath || 'powershell.exe')
  const quotedShell = /[\s"]/u.test(shell) ? `"${shell.replaceAll('"', '\\"')}"` : shell
  return `${quotedShell} -NoLogo -NoProfile -NonInteractive -EncodedCommand ${encoded}`
}

function formatResult(result) {
  const stdout = String(result.StdOut ?? '')
  const stderr = String(result.StdErr ?? '')
  const exitCode = Number(result.ExitCode ?? -1)
  const parts = []
  if (stdout.length > 0) parts.push(stdout.replace(/\s+$/u, ''))
  if (stderr.length > 0) parts.push(`[stderr]\n${stderr.replace(/\s+$/u, '')}`)
  if (result.TimedOut) parts.push('[timed out]')
  if (exitCode !== 0) parts.push(`[exit code: ${exitCode}]`)
  return parts.length > 0 ? parts.join('\n') : '(no output)'
}

function failure(code, message) {
  const text = `[${code}] ${message}`
  return {
    isError: true,
    error: {
      message,
      info: { name: 'mcp_hub_sandbox', code },
    },
    content: [{ type: 'text', text }],
  }
}

class ExecutorClient {
  constructor(settings) {
    this.settings = settings
    this.pipePath = `\\\\.\\pipe\\${settings.pipeName}`
    this.socket = null
    this.buffer = Buffer.alloc(0)
    this.pending = new Map()
    this.starting = null
    this.child = null
    this.disposed = false
  }

  async request(action, payload, signal) {
    if (this.disposed) throw new Error('sandbox plugin has been unloaded')
    if (signal?.aborted) throw new Error('sandbox request aborted')
    await this.ensureConnected()
    const id = randomUUID()
    return await new Promise((resolve, reject) => {
      // Drop a socket that has gone quiet only when nothing else still depends
      // on it: a short state-poll timeout must never tear down the connection an
      // in-flight command is using.
      const teardownIfIdle = () => {
        if (this.pending.size === 0) this.onSocketError(new Error('sandbox socket reset'))
      }
      const timeout = setTimeout(() => {
        this.pending.delete(id)
        teardownIfIdle()
        reject(new Error('sandbox executor request timed out'))
      }, this.settings.requestTimeoutMs)
      const abort = () => {
        clearTimeout(timeout)
        this.pending.delete(id)
        teardownIfIdle()
        reject(new Error('sandbox request aborted'))
      }
      signal?.addEventListener('abort', abort, { once: true })
      this.pending.set(id, {
        resolve: (value) => {
          clearTimeout(timeout)
          signal?.removeEventListener('abort', abort)
          resolve(value)
        },
        reject: (error) => {
          clearTimeout(timeout)
          signal?.removeEventListener('abort', abort)
          reject(error)
        },
      })
      const body = Buffer.from(JSON.stringify({ RequestId: id, Action: action, Payload: payload }), 'utf8')
      const header = Buffer.alloc(4)
      header.writeInt32LE(body.length, 0)
      try {
        this.socket.write(Buffer.concat([header, body]))
      } catch (error) {
        this.pending.delete(id)
        clearTimeout(timeout)
        reject(error)
      }
    })
  }

  async ensureConnected() {
    if (this.socket && !this.socket.destroyed) return
    try {
      await this.connectOnce()
      return
    } catch { /* executor may not be running */ }
    // Self-heal a missing binary (first run after installation, or a wiped
    // profile) before spawning.
    ensureExecutorInstalled()
    if (this.settings.autoStart !== false) await this.startExecutor()
    let lastError
    for (let attempt = 0; attempt < 80; attempt += 1) {
      try {
        await this.connectOnce()
        return
      } catch (error) {
        lastError = error
        await delay(125)
      }
    }
    throw new Error(`Cannot connect to sandbox executor at ${this.pipePath}: ${lastError?.message ?? 'unknown error'}`)
  }

  connectOnce() {
    return new Promise((resolve, reject) => {
      const socket = net.createConnection({ path: this.pipePath })
      let settled = false
      const finish = (error) => {
        if (settled) return
        settled = true
        clearTimeout(timer)
        if (error) {
          socket.destroy()
          reject(error)
        } else {
          this.socket = socket
          this.buffer = Buffer.alloc(0)
          socket.on('data', (chunk) => this.onData(chunk))
          socket.on('error', (error) => this.onSocketError(error))
          socket.on('close', () => this.onSocketError(new Error('sandbox executor disconnected')))
          resolve()
        }
      }
      const timer = setTimeout(() => finish(new Error('connect timeout')), 1200)
      socket.once('connect', () => finish())
      socket.once('error', (error) => finish(error))
    })
  }

  async startExecutor() {
    if (this.starting) return await this.starting
    this.starting = (async () => {
      const executable = this.resolveExecutor()
      if (!executable) throw new Error('sandbox executor path is not configured')
      if (!fs.existsSync(executable)) throw new Error(`sandbox executor not found: ${executable}`)
      const child = spawn(executable, [], {
        stdio: 'ignore',
        windowsHide: true,
        cwd: path.dirname(executable),
      })
      this.child = child
      child.on('error', () => { this.child = null })
      child.on('exit', () => { this.child = null })
    })()
    try {
      await this.starting
    } finally {
      this.starting = null
    }
  }

  resolveExecutor() {
    const configured = this.settings.executorPath
    if (typeof configured === 'string' && configured.length > 0 && fs.existsSync(configured))
      return configured
    const local = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local')
    const dshHome = process.env.DSH_HOME || path.join(os.homedir(), '.dsh')
    const candidates = [
      process.env.MCPHUB_SANDBOX_EXECUTOR,
      path.join(dshHome, 'sandbox', 'executor', 'MCPHub.SandboxExecutor.exe'),
      path.join(local, 'MCPHub', 'sandbox-executor', 'MCPHub.SandboxExecutor.exe'),
      path.join(local, 'MCPHubSandbox', 'MCPHub.SandboxExecutor.exe'),
      typeof configured === 'string' && configured.length > 0 ? configured : undefined,
    ].filter((entry) => typeof entry === 'string' && entry.length > 0)
    return candidates.find((entry) => fs.existsSync(entry)) ?? candidates[0]
  }

  onData(chunk) {
    this.buffer = Buffer.concat([this.buffer, chunk])
    while (this.buffer.length >= 4) {
      const length = this.buffer.readInt32LE(0)
      if (length <= 0 || length > 8 * 1024 * 1024) {
        this.onSocketError(new Error('invalid sandbox frame'))
        return
      }
      if (this.buffer.length < 4 + length) return
      const body = this.buffer.subarray(4, 4 + length)
      this.buffer = this.buffer.subarray(4 + length)
      try {
        const message = JSON.parse(body.toString('utf8'))
        const pending = this.pending.get(message.RequestId)
        if (!pending) continue
        this.pending.delete(message.RequestId)
        pending.resolve(message)
      } catch (error) {
        this.onSocketError(error instanceof Error ? error : new Error(String(error)))
        return
      }
    }
  }

  onSocketError(error) {
    if (this.socket) {
      this.socket.destroy()
      this.socket = null
    }
    for (const pending of this.pending.values()) pending.reject(error)
    this.pending.clear()
  }

  /**
   * One request on its own short-lived pipe connection. Status surfaces use
   * this instead of the shared socket: the executor handles one request at a
   * time per connection, so sharing the command connection would queue a Ping
   * behind a running command, time out, and make a healthy sandbox look offline.
   */
  async requestIsolated(action, payload, timeoutMs = 4000) {
    const socket = net.createConnection({ path: this.pipePath })
    return await new Promise((resolve, reject) => {
      let settled = false
      let buffer = Buffer.alloc(0)
      const finish = (error, value) => {
        if (settled) return
        settled = true
        clearTimeout(timer)
        try { socket.destroy() } catch { /* already gone */ }
        if (error) reject(error)
        else resolve(value)
      }
      const timer = setTimeout(() => finish(new Error('sandbox status request timed out')), timeoutMs)
      socket.on('error', (error) => finish(error))
      socket.on('connect', () => {
        const body = Buffer.from(JSON.stringify({ RequestId: randomUUID(), Action: action, Payload: payload }), 'utf8')
        const header = Buffer.alloc(4)
        header.writeInt32LE(body.length, 0)
        socket.write(Buffer.concat([header, body]))
      })
      socket.on('data', (chunk) => {
        buffer = Buffer.concat([buffer, chunk])
        if (buffer.length < 4) return
        const length = buffer.readInt32LE(0)
        if (length <= 0 || length > 8 * 1024 * 1024) {
          finish(new Error('invalid sandbox frame'))
          return
        }
        if (buffer.length < 4 + length) return
        try {
          finish(null, JSON.parse(buffer.subarray(4, 4 + length).toString('utf8')))
        } catch (error) {
          finish(error instanceof Error ? error : new Error(String(error)))
        }
      })
    })
  }

  dispose() {
    this.disposed = true
    this.onSocketError(new Error('sandbox plugin disposed'))
  }
}

function delay(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms))
}
