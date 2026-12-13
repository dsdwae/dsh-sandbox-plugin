// Integration check for the Host half without DSH: import the real index.js,
// mount it on a fake context and fake web server, then call the real route
// handlers. Never touches the elevated keeper start path (that would raise UAC).
import { pathToFileURL } from 'node:url'
import { Readable } from 'node:stream'

const mod = await import(pathToFileURL('E:/ink/dsh-sandbox-plugin/index.js').href)
const routes = new Map()
const server = {
  register({ path, handler }) {
    routes.set(path, handler)
    return () => routes.delete(path)
  },
}
const ctx = {
  effect(fn) { const dispose = fn(); return () => { try { dispose && dispose() } catch {} } },
  on() { return () => {} },
  inject(_names, cb) { cb({ webServer: server }) },
}
mod.apply(ctx, {})
console.log('routes:', [...routes.keys()].join(', '))

function call(method, path, body) {
  return new Promise((resolve) => {
    const req = Readable.from(body === undefined ? [] : [Buffer.from(body, 'utf8')])
    req.method = method
    const res = {
      statusCode: 200,
      headers: {},
      setHeader(name, value) { this.headers[name.toLowerCase()] = value },
      end(text) { resolve({ status: this.statusCode, headers: this.headers, body: text ?? '' }) },
    }
    routes.get(path)(req, res)
  })
}

const state = await call('GET', '/plugins/dsh-sandbox/state')
const parsed = JSON.parse(state.body)
console.log('state:', {
  status: state.status,
  online: parsed.online,
  sandboxOn: parsed.sandboxOn,
  degraded: parsed.degraded,
  keeperInstalled: parsed.desktop?.keeperInstalled,
  keeperRunning: parsed.desktop?.keeperRunning,
  protectionRequested: parsed.desktop?.requested,
  blockedTools: (parsed.config?.BlockedTools || []).length,
  auditEntries: (parsed.audit?.entries || []).length,
})

const setKeyword = await call('POST', '/plugins/dsh-sandbox/config', '{"blockedTools":["probe-keyword"]}')
const afterKeyword = JSON.parse(setKeyword.body)
console.log('set keyword:', afterKeyword.config?.BlockedTools)

const cleared = await call('POST', '/plugins/dsh-sandbox/config', '{"blockedTools":[]}')
console.log('cleared keywords:', JSON.parse(cleared.body).config?.BlockedTools)

const stop = await call('POST', '/plugins/dsh-sandbox/desktop', '{"action":"stop"}')
const stopState = JSON.parse(stop.body)
console.log('stop protection:', {
  status: stop.status,
  requested: stopState.desktop?.requested,
  active: stopState.desktop?.active,
})

const exportRes = await call('GET', '/plugins/dsh-sandbox/audit/export')
console.log('export:', {
  status: exportRes.status,
  disposition: exportRes.headers['content-disposition'],
  bytes: exportRes.body.length,
})

const clearRes = await call('POST', '/plugins/dsh-sandbox/audit/clear', '{}')
console.log('clear audit:', clearRes.status, JSON.parse(clearRes.body).cleared)
process.exit(0)
