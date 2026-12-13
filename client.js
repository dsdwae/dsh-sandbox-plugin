window.__ModuleLoader__.load({
  id: '@local/mcp-hub-sandbox',
  factory(require) {
    const React = require('react')
    const h = React.createElement

    // ── in-package store ────────────────────────────────────────────────────
    // The badge, the composer button and the floating console live in three
    // different slots, so they share one tiny observable instead of props.
    const OPEN_KEY = 'dshsb.console.open'
    const POS_KEY = 'dshsb.console.pos'

    function readJSON(key, fallback) {
      try {
        const raw = window.localStorage.getItem(key)
        return raw ? JSON.parse(raw) : fallback
      } catch {
        return fallback
      }
    }

    function writeJSON(key, value) {
      try { window.localStorage.setItem(key, JSON.stringify(value)) } catch { /* private mode */ }
    }

    const consoleStore = (() => {
      let open = readJSON(OPEN_KEY, false) === true
      const listeners = new Set()
      const emit = () => { for (const listener of listeners) listener(open) }
      return {
        isOpen: () => open,
        setOpen(next) {
          if (open === next) return
          open = next
          writeJSON(OPEN_KEY, open)
          emit()
        },
        toggle() { this.setOpen(!open) },
        subscribe(listener) {
          listeners.add(listener)
          return () => listeners.delete(listener)
        },
      }
    })()

    function useConsoleOpen() {
      const [open, setOpen] = React.useState(consoleStore.isOpen())
      React.useEffect(() => consoleStore.subscribe(setOpen))
      return open
    }

    // ── host data ───────────────────────────────────────────────────────────
    function request(path, options) {
      return fetch(path, { credentials: 'same-origin', ...options }).then(async (response) => {
        const body = await response.json().catch(() => ({}))
        if (!response.ok) throw new Error(body.error || `HTTP ${response.status}`)
        return body
      })
    }

    function useSandboxState() {
      const [state, setState] = React.useState(null)
      const [error, setError] = React.useState(null)
      const load = React.useCallback(async () => {
        try {
          const next = await request('/plugins/dsh-sandbox/state')
          setState((previous) => ({ ...(previous || {}), ...next }))
          setError(null)
        } catch (err) {
          setError(err instanceof Error ? err.message : String(err))
        }
      }, [])
      React.useEffect(() => {
        load()
        const timer = setInterval(load, 10000)
        return () => clearInterval(timer)
      }, [load])
      return { state, setState, error, load }
    }

    // ── derived model ───────────────────────────────────────────────────────
    function modelOf(state) {
      const config = state?.config
      const sandboxOn = state?.sandboxOn ?? (config ? config.EnforceSandbox !== false : null)
      const online = state?.online === true
      const protection = {
        requested: Boolean(state?.desktop?.requested),
        active: Boolean(state?.desktop?.active),
        keeperInstalled: state?.desktop?.keeperInstalled ?? null,
        keeperRunning: state?.desktop?.keeperRunning ?? null,
        warning: state?.desktop?.warning || null,
      }
      let tone = 'idle'
      let word = '未就绪'
      let line = '正在读取沙箱状态…'
      if (sandboxOn === false) {
        tone = 'err'; word = '已停用'
        line = 'pwsh 不再进入 AppContainer，命令在你自己的权限下运行。'
      } else if (sandboxOn && online) {
        tone = state?.degraded ? 'warn' : 'ok'
        word = state?.degraded ? '降级' : '受保护'
        line = state?.degraded
          ? '隔离生效，但有项目未就绪，详见下方状态。'
          : '命令在 AppContainer 中执行，工作目录受限。'
      } else if (sandboxOn) {
        tone = 'warn'; word = '离线'
        line = '执行器没有应答，命令暂时无法进入沙箱。'
      }
      const audit = Array.isArray(state?.audit?.entries) ? state.audit.entries : []
      const extraRoots = Array.isArray(state?.roots?.extra)
        ? state.roots.extra
        : (Array.isArray(config?.ExtraRoots) ? config.ExtraRoots : [])
      const blockedTools = Array.isArray(config?.BlockedTools) ? config.BlockedTools : []
      return {
        config, sandboxOn, online, protection, tone, word, line, audit, extraRoots, blockedTools,
        working: state?.roots?.working || '',
        commands: state?.stats?.commands ?? 0,
        executorPath: state?.executorPath || '',
        configPath: state?.configPath || '',
        network: config ? config.EnableNetwork !== false : true,
        warnings: [state?.health?.Warning, state?.desktop?.warning].filter(Boolean),
        auditError: state?.audit?.error || null,
      }
    }

    function shortTime(value) {
      if (!value) return '—'
      const text = String(value)
      const match = text.match(/T(\d{2}:\d{2}:\d{2})/)
      if (match) return match[1]
      const date = new Date(text)
      if (Number.isNaN(date.getTime())) return text.slice(0, 19)
      return `${String(date.getHours()).padStart(2, '0')}:${String(date.getMinutes()).padStart(2, '0')}:${String(date.getSeconds()).padStart(2, '0')}`
    }

    function clip(text, limit) {
      const single = String(text || '').replace(/\s+/g, ' ').trim()
      return single.length > limit ? `${single.slice(0, limit)}…` : single
    }

    function boolText(value, yes, no) {
      if (value === null || value === undefined) return '—'
      return value ? yes : no
    }

    // ── styles ──────────────────────────────────────────────────────────────
    const CSS = `
      .sbx-layer{position:fixed;inset:0;pointer-events:none;z-index:2147483000}
      .sbx-panel{position:fixed;width:430px;max-height:min(78vh,660px);display:flex;flex-direction:column;
        pointer-events:auto;border-radius:16px;overflow:hidden;
        background:var(--dsw-alias-bg-overlay,#fff);color:var(--dsw-alias-label-primary,#14161a);
        border:1px solid var(--dsw-alias-border-l1,#e6e8ec);
        box-shadow:0 18px 48px rgba(15,18,24,.18),0 2px 8px rgba(15,18,24,.08);
        font:13px/1.5 "Segoe UI","Microsoft YaHei",system-ui,sans-serif}
      .sbx-head{display:flex;align-items:center;gap:9px;padding:11px 12px 11px 13px;cursor:grab;
        border-bottom:1px solid var(--dsw-alias-border-l1,#e6e8ec);
        background:linear-gradient(180deg,rgba(77,107,254,.055),rgba(77,107,254,0) 78%)}
      .sbx-head.dragging{cursor:grabbing}
      .sbx-mark{width:26px;height:26px;border-radius:8px;display:flex;align-items:center;justify-content:center;
        color:var(--dsw-alias-brand-primary,#4d6bfe);background:rgba(77,107,254,.1);flex:none}
      .sbx-grip{display:grid;grid-template-columns:repeat(2,2px);gap:2px;margin-left:1px;opacity:.28;flex:none}
      .sbx-grip i{width:2px;height:2px;border-radius:50%;background:currentColor;display:block}
      .sbx-title{font-size:13px;font-weight:650;letter-spacing:.01em}
      .sbx-state{margin-left:auto;display:inline-flex;align-items:center;gap:6px;font-size:11.5px;
        color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-dot{width:7px;height:7px;border-radius:50%;background:var(--dsw-alias-state-idle-primary,#9aa1ab);flex:none}
      .sbx-tone-ok .sbx-dot{background:var(--dsw-alias-state-success-primary,#12925d);box-shadow:0 0 0 3px rgba(18,146,93,.13)}
      .sbx-tone-warn .sbx-dot{background:var(--dsw-alias-state-warn-primary,#c07d09);box-shadow:0 0 0 3px rgba(192,125,9,.14)}
      .sbx-tone-err .sbx-dot{background:var(--dsw-alias-state-error-primary,#d1373a);box-shadow:0 0 0 3px rgba(209,55,58,.13)}
      .sbx-dot.sbx-tone-ok{background:var(--dsw-alias-state-success-primary,#12925d)}
      .sbx-dot.sbx-tone-warn{background:var(--dsw-alias-state-warn-primary,#c07d09)}
      .sbx-dot.sbx-tone-err{background:var(--dsw-alias-state-error-primary,#d1373a)}
      .sbx-dot.sbx-tone-idle{background:var(--dsw-alias-state-idle-primary,#9aa1ab)}
      .sbx-x{width:24px;height:24px;border:0;border-radius:7px;background:transparent;color:var(--dsw-alias-label-secondary,#6b7280);
        cursor:pointer;font-size:15px;line-height:1;display:flex;align-items:center;justify-content:center;flex:none}
      .sbx-x:hover{background:var(--dsw-alias-bg-layer-2,#f1f2f4);color:var(--dsw-alias-label-primary,#14161a)}
      .sbx-body{overflow:auto;padding:0}
      .sbx-hero{padding:13px 15px 14px;border-bottom:1px solid var(--dsw-alias-border-l1,#e6e8ec);
        background:linear-gradient(180deg,rgba(77,107,254,.05),rgba(77,107,254,0) 72%)}
      .sbx-hero-word{font-size:19px;font-weight:650;letter-spacing:-.01em;display:flex;align-items:center;gap:8px}
      .sbx-hero-line{margin-top:3px;font-size:11.5px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-metrics{display:flex;border-bottom:1px solid var(--dsw-alias-border-l1,#e6e8ec)}
      .sbx-metric{flex:1;padding:10px 15px;border-right:1px solid var(--dsw-alias-border-l1,#e6e8ec);min-width:0}
      .sbx-metric:last-child{border-right:0}
      .sbx-metric b{display:block;font:600 16px/1.2 ui-monospace,SFMono-Regular,Consolas,monospace;
        font-variant-numeric:tabular-nums}
      .sbx-metric span{font-size:11px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-sec{padding:12px 15px;border-bottom:1px solid var(--dsw-alias-border-l1,#e6e8ec)}
      .sbx-sec:last-of-type{border-bottom:0}
      .sbx-sec-h{display:flex;align-items:baseline;gap:8px;font-size:12px;font-weight:650;margin-bottom:9px}
      .sbx-hint{font-weight:400;font-size:11px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-protect{display:flex;align-items:center;gap:12px}
      .sbx-protect-copy{min-width:0;flex:1}
      .sbx-protect-copy strong{display:block;font-size:12.5px;font-weight:600}
      .sbx-protect-copy span{font-size:11.5px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-btn{height:28px;padding:0 12px;border-radius:8px;border:1px solid var(--dsw-alias-border-l2,#d3d7de);
        background:var(--dsw-alias-bg-layer-1,#fff);color:var(--dsw-alias-label-primary,#14161a);
        font:inherit;font-size:12px;cursor:pointer;flex:none}
      .sbx-btn:hover{background:var(--dsw-alias-bg-layer-2,#f1f2f4)}
      .sbx-btn.primary{background:var(--dsw-alias-brand-primary,#4d6bfe);border-color:transparent;color:#fff}
      .sbx-btn.primary:hover{filter:brightness(1.05)}
      .sbx-btn.ghost{background:transparent;border-color:transparent;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-btn.ghost:hover{background:var(--dsw-alias-bg-layer-2,#f1f2f4);color:var(--dsw-alias-label-primary,#14161a)}
      .sbx-btn:disabled{opacity:.5;cursor:default}
      .sbx-sub{margin-top:8px;font-size:11px;color:var(--dsw-alias-label-secondary,#6b7280);
        display:flex;gap:10px;flex-wrap:wrap}
      .sbx-root{display:flex;align-items:center;gap:8px;padding:6px 8px;border-radius:8px;
        background:var(--dsw-alias-bg-layer-2,#f1f2f4);margin-bottom:6px}
      .sbx-root .path{flex:1;min-width:0;font:11.5px/1.5 ui-monospace,SFMono-Regular,Consolas,monospace;
        overflow:hidden;text-overflow:ellipsis;white-space:nowrap;direction:rtl;text-align:left}
      .sbx-root em{font-style:normal;font-size:10.5px;color:var(--dsw-alias-label-secondary,#6b7280);flex:none}
      .sbx-chip-x{border:0;background:transparent;color:var(--dsw-alias-label-secondary,#6b7280);cursor:pointer;
        font-size:13px;line-height:1;padding:2px 3px;border-radius:5px;flex:none}
      .sbx-chip-x:hover{background:rgba(209,55,58,.12);color:var(--dsw-alias-state-error-primary,#d1373a)}
      .sbx-add{display:flex;gap:6px;margin-top:7px}
      .sbx-add input{flex:1;min-width:0;height:28px;padding:0 9px;border-radius:8px;
        border:1px solid var(--dsw-alias-border-l1,#e6e8ec);background:var(--dsw-alias-bg-layer-1,#fff);
        color:var(--dsw-alias-label-primary,#14161a);font:11.5px/1 ui-monospace,SFMono-Regular,Consolas,monospace}
      .sbx-add input:focus{outline:2px solid var(--dsw-alias-brand-primary,#4d6bfe);outline-offset:-1px}
      .sbx-err{color:var(--dsw-alias-state-error-primary,#d1373a);font-size:11px;margin-top:6px}
      .sbx-audit{max-height:168px;overflow:auto;margin:-2px -4px 0;padding:0 4px}
      .sbx-arow{display:flex;gap:8px;padding:6px 0;border-top:1px dashed var(--dsw-alias-border-l1,#e6e8ec)}
      .sbx-arow:first-child{border-top:0}
      .sbx-atime{font:11px/1.6 ui-monospace,Consolas,monospace;color:var(--dsw-alias-label-secondary,#6b7280);flex:none}
      .sbx-amain{min-width:0;flex:1}
      .sbx-acmd{font-size:11.5px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      .sbx-apath{font:10.5px/1.5 ui-monospace,Consolas,monospace;color:var(--dsw-alias-label-secondary,#6b7280);
        overflow:hidden;text-overflow:ellipsis;white-space:nowrap;direction:rtl;text-align:left}
      .sbx-tag{flex:none;font-size:10px;padding:1px 6px;border-radius:999px;align-self:flex-start;margin-top:1px}
      .sbx-tag.warn{background:rgba(192,125,9,.14);color:#8a5a06}
      .sbx-tag.err{background:rgba(209,55,58,.12);color:#a8272a}
      .sbx-empty{font-size:11.5px;color:var(--dsw-alias-label-secondary,#6b7280);padding:4px 0 2px}
      .sbx-foot{display:flex;align-items:center;gap:8px;padding:9px 12px;border-top:1px solid var(--dsw-alias-border-l1,#e6e8ec);
        background:var(--dsw-alias-bg-base,#f7f7f8);font-size:11px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-foot .grow{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      .sbx-badge{display:inline-flex;align-items:center;gap:6px;height:26px;padding:0 9px;border-radius:999px;
        border:1px solid var(--dsw-alias-border-l1,#e6e8ec);background:var(--dsw-alias-bg-layer-1,#fff);
        color:var(--dsw-alias-label-secondary,#6b7280);font-size:11.5px;cursor:pointer;flex:none}
      .sbx-badge:hover{background:var(--dsw-alias-bg-layer-2,#f1f2f4);color:var(--dsw-alias-label-primary,#14161a)}
      .sbx-round{position:relative;display:inline-flex;align-items:center;justify-content:center;width:36px;height:36px;
        border-radius:50%;border:1px solid var(--dsw-alias-border-l1,#e6e8ec);background:var(--dsw-alias-bg-layer-1,#fff);
        color:var(--dsw-alias-label-secondary,#6b7280);cursor:pointer;flex:none}
      .sbx-round:hover{background:var(--dsw-alias-bg-layer-2,#f1f2f4);color:var(--dsw-alias-label-primary,#14161a)}
      .sbx-round .sbx-dot{position:absolute;right:5px;bottom:5px;width:6px;height:6px;box-shadow:none}
      .sbx-navicon{display:flex}
      .sbx-page{max-width:780px;padding:2px 2px 32px;color:var(--dsw-alias-label-primary,#14161a);font-size:13px;line-height:1.55}
      .sbx-page-head{display:flex;align-items:flex-start;justify-content:space-between;gap:16px;margin-bottom:16px}
      .sbx-page-title{font-size:20px;font-weight:650;letter-spacing:-.015em}
      .sbx-page-sub{margin-top:3px;font-size:12px;color:var(--dsw-alias-label-secondary,#6b7280)}
      .sbx-pill{display:inline-flex;align-items:center;gap:7px;height:28px;padding:0 12px;border-radius:999px;
        background:var(--dsw-alias-bg-layer-2,#f1f2f4);font-size:12px;color:var(--dsw-alias-label-primary,#14161a);flex:none}
      .sbx-card{margin-top:14px;padding:14px 16px;border-radius:14px;background:var(--dsw-alias-bg-layer-1,#fff);
        border:1px solid var(--dsw-alias-border-l1,#e6e8ec)}
      .sbx-card:first-of-type{margin-top:0}
      .sbx-card-h{display:flex;align-items:baseline;gap:8px;font-size:13px;font-weight:650;margin-bottom:10px}
      .sbx-row{display:flex;align-items:center;justify-content:space-between;gap:16px;padding:8px 0;
        border-top:1px solid var(--dsw-alias-border-l1,#e6e8ec)}
      .sbx-row:first-of-type{border-top:0;padding-top:0}
      .sbx-row-k{font-size:12px;flex:none}
      .sbx-row-v{font-size:12px;color:var(--dsw-alias-label-secondary,#6b7280);max-width:72%;
        overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      .sbx-metrics-inline{margin-top:12px;border:1px solid var(--dsw-alias-border-l1,#e6e8ec);border-radius:11px;
        background:var(--dsw-alias-bg-layer-2,#f1f2f4)}
      .sbx-metrics-inline .sbx-metric{padding:9px 13px}
      .sbx-actions{display:flex;gap:8px;margin-top:12px}
      .sbx-btn.sm{height:23px;padding:0 8px;font-size:11px;border-radius:7px}
      .sbx-spacer{flex:1}
      .sbx-hero-card{position:relative;overflow:hidden}
      .sbx-watermark{position:absolute;right:-16px;top:-22px;color:var(--dsw-alias-brand-primary,#4d6bfe);
        opacity:.055;pointer-events:none;line-height:0}
      .sbx-watermark svg{width:132px;height:132px}
    `

    // ── primitives ──────────────────────────────────────────────────────────
    const Shield = () => h('svg', {
      width: 15, height: 15, viewBox: '0 0 24 24', fill: 'none', stroke: 'currentColor',
      strokeWidth: 1.7, strokeLinecap: 'round', strokeLinejoin: 'round', 'aria-hidden': 'true',
    }, h('path', { d: 'M12 3l7 3v6c0 4.3-3 7.5-7 9-4-1.5-7-4.7-7-9V6l7-3z' }))

    function Metric({ value, label }) {
      return h('div', { className: 'sbx-metric' }, h('b', null, String(value)), h('span', null, label))
    }

    function RootRow({ path, removable, onRemove }) {
      return h('div', { className: 'sbx-root' },
        h('span', { className: 'path', title: path }, path),
        removable
          ? h('button', { type: 'button', className: 'sbx-chip-x', title: '移除', onClick: onRemove }, '×')
          : h('em', null, '工作目录'))
    }

    function AuditRow({ entry }) {
      const warn = entry.kind === 'outside-path'
      return h('div', { className: 'sbx-arow' },
        h('span', { className: 'sbx-atime' }, shortTime(entry.at)),
        h('span', { className: 'sbx-tag ' + (warn ? 'warn' : 'err') }, warn ? '越权路径' : '策略拦截'),
        h('div', { className: 'sbx-amain' },
          h('div', { className: 'sbx-acmd', title: entry.command }, clip(entry.command, 64)),
          entry.paths && entry.paths.length
            ? h('div', { className: 'sbx-apath', title: entry.paths.join('\n') }, entry.paths.join('  ·  '))
            : null))
    }

    // ── floating console ────────────────────────────────────────────────────
    function SandboxConsole() {
      const open = useConsoleOpen()
      const { state, setState, error, load } = useSandboxState()
      const [busy, setBusy] = React.useState(false)
      const [notice, setNotice] = React.useState(null)
      const [draft, setDraft] = React.useState('')
      const [kwDraft, setKwDraft] = React.useState('')
      const [confirmClear, setConfirmClear] = React.useState(false)
      const [pos, setPos] = React.useState(() => readJSON(POS_KEY, null))
      const [dragging, setDragging] = React.useState(false)
      const dragRef = React.useRef(null)

      const model = modelOf(state)

      React.useEffect(() => {
        if (!open) return undefined
        const onKey = (event) => { if (event.key === 'Escape') consoleStore.setOpen(false) }
        window.addEventListener('keydown', onKey)
        return () => window.removeEventListener('keydown', onKey)
      }, [open])

      function startDrag(event) {
        if (event.button !== undefined && event.button !== 0) return
        // The title bar is also a drag handle. Starting a drag from a control
        // captures the pointer and swallows that control's click, which is why
        // the close button appeared dead. Never drag from an interactive child.
        const target = event.target
        if (target && typeof target.closest === 'function' &&
            target.closest('button,input,textarea,select,a,[data-no-drag]')) return
        const rect = event.currentTarget.parentElement.getBoundingClientRect()
        dragRef.current = { dx: event.clientX - rect.left, dy: event.clientY - rect.top, w: rect.width, h: rect.height }
        setDragging(true)
        event.currentTarget.setPointerCapture?.(event.pointerId)
      }

      function onDrag(event) {
        const drag = dragRef.current
        if (!drag) return
        const maxX = Math.max(8, window.innerWidth - drag.w - 8)
        const maxY = Math.max(8, window.innerHeight - 60)
        const next = {
          x: Math.min(Math.max(8, event.clientX - drag.dx), maxX),
          y: Math.min(Math.max(8, event.clientY - drag.dy), maxY),
        }
        setPos(next)
      }

      function endDrag() {
        if (!dragRef.current) return
        dragRef.current = null
        setDragging(false)
        if (pos) writeJSON(POS_KEY, pos)
      }

      async function post(path, body) {
        setBusy(true)
        setNotice(null)
        try {
          const next = await request(path, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
          })
          setState((previous) => ({ ...(previous || {}), ...next }))
        } catch (err) {
          setNotice(err instanceof Error ? err.message : String(err))
        } finally {
          setBusy(false)
        }
      }

      const protectionLabel = model.protection.active
        ? '已开启'
        : model.protection.requested
          ? '正在建立'
          : '已关闭'
      const protectionLine = model.protection.active
        ? '沙箱进程运行在私有桌面上，截屏与桌面读取被隔离。'
        : '桌面截屏在沙箱内仍可用。开启时会弹出一次管理员授权，并出现一个需要保持打开的窗口。'

      const fallback = {
        x: Math.max(12, window.innerWidth - 462),
        y: 84,
      }
      const position = pos || fallback

      if (!open) return null

      return h('div', { className: 'sbx-layer' },
        h('style', { key: 'sbx-css', 'data-dshsb': '1' }, CSS),
        h('div', {
          className: 'sbx-panel',
          style: { left: `${position.x}px`, top: `${position.y}px` },
          role: 'dialog',
          'aria-label': '沙箱控制台',
        },
          h('header', {
            className: 'sbx-head' + (dragging ? ' dragging' : ''),
            onPointerDown: startDrag,
            onPointerMove: onDrag,
            onPointerUp: endDrag,
            onPointerCancel: endDrag,
          },
            h('span', { className: 'sbx-mark' }, h(Shield)),
            h('span', { className: 'sbx-title' }, '沙箱'),
            h('span', { className: 'sbx-grip', 'aria-hidden': 'true' },
              [0, 1, 2, 3, 4, 5].map((index) => h('i', { key: index }))),
            h('span', { className: 'sbx-state' },
              h('i', { className: 'sbx-dot sbx-tone-' + model.tone })),
            h('button', {
              type: 'button', className: 'sbx-x', title: '关闭', 'aria-label': '关闭',
              onPointerDown: (event) => event.stopPropagation(),
              onClick: (event) => {
                event.stopPropagation()
                consoleStore.setOpen(false)
              },
            }, '×')),

          h('div', { className: 'sbx-body' },
            h('div', { className: 'sbx-hero' },
              h('div', { className: 'sbx-hero-word' }, model.word),
              h('div', { className: 'sbx-hero-line' }, model.line),
              model.warnings.length
                ? h('div', { className: 'sbx-err' }, model.warnings.join(' / '))
                : null),
            error ? h('div', { className: 'sbx-err', style: { padding: '0 15px 10px' } }, error) : null,

            h('div', { className: 'sbx-metrics' },
              h(Metric, { value: model.commands, label: '本次执行' }),
              h(Metric, { value: model.audit.length, label: '越权记录' }),
              h(Metric, { value: model.extraRoots.length, label: '额外目录' })),

            h('section', { className: 'sbx-sec' },
              h('div', { className: 'sbx-sec-h' }, '屏幕防护', h('span', { className: 'sbx-hint' }, '唯一需要你手动开启的一项')),
              h('div', { className: 'sbx-protect' },
                h('div', { className: 'sbx-protect-copy' },
                  h('strong', null, protectionLabel),
                  h('span', null, protectionLine)),
                h('button', {
                  type: 'button',
                  className: 'sbx-btn' + (model.protection.active ? '' : ' primary'),
                  disabled: busy || (model.protection.keeperInstalled === false && !model.protection.active),
                  onClick: () => post('/plugins/dsh-sandbox/desktop', { action: model.protection.active ? 'stop' : 'start' }),
                }, model.protection.active ? '关闭防护' : '启动防护')),
              h('div', { className: 'sbx-sub' },
                h('span', null, `守护窗口 ${boolText(model.protection.keeperRunning, '运行中', '未运行')}`),
                h('span', null, model.protection.keeperInstalled ? '程序就绪' : '守护程序缺失'))),

            h('section', { className: 'sbx-sec' },
              h('div', { className: 'sbx-sec-h' }, '允许访问的目录', h('span', { className: 'sbx-hint' }, '工作目录之外')),
              h(RootRow, { path: model.working || '（尚未执行命令）' }),
              model.extraRoots.map((root) => h(RootRow, {
                key: root,
                path: root,
                removable: true,
                onRemove: () => post('/plugins/dsh-sandbox/config', {
                  extraRoots: model.extraRoots.filter((item) => item !== root),
                }),
              })),
              h('div', { className: 'sbx-add' },
                h('input', {
                  value: draft,
                  placeholder: 'D:\\projects 或 \\\\server\\share',
                  onChange: (event) => setDraft(event.target.value),
                  onKeyDown: (event) => { if (event.key === 'Enter' && draft.trim()) addRoot() },
                }),
                h('button', {
                  type: 'button', className: 'sbx-btn', disabled: busy || !draft.trim(),
                  onClick: addRoot,
                }, '添加')),
              notice ? h('div', { className: 'sbx-err' }, notice) : null),

            h('section', { className: 'sbx-sec' },
              h('div', { className: 'sbx-sec-h' }, '策略关键词', h('span', { className: 'sbx-hint' }, '文本过滤，非安全边界')),
              model.blockedTools.length
                ? model.blockedTools.map((keyword) => h('div', { className: 'sbx-root', key: keyword },
                    h('span', { className: 'path' }, keyword),
                    h('button', {
                      type: 'button', className: 'sbx-chip-x', title: '移除',
                      onClick: () => post('/plugins/dsh-sandbox/config', {
                        blockedTools: model.blockedTools.filter((item) => item !== keyword),
                      }),
                    }, '×')))
                : h('div', { className: 'sbx-empty' }, '暂无关键词。'),
              h('div', { className: 'sbx-add' },
                h('input', {
                  value: kwDraft,
                  placeholder: '例如 screenshot',
                  onChange: (event) => setKwDraft(event.target.value),
                  onKeyDown: (event) => { if (event.key === 'Enter' && kwDraft.trim()) addKeyword() },
                }),
                h('button', { type: 'button', className: 'sbx-btn', disabled: busy || !kwDraft.trim(), onClick: addKeyword }, '添加'))),

            h('section', { className: 'sbx-sec' },
              h('div', { className: 'sbx-sec-h' }, '越权记录', h('span', { className: 'sbx-hint' }, '按命令行推断'),
                h('span', { className: 'sbx-spacer' }),
                h('button', {
                  type: 'button', className: 'sbx-btn ghost sm',
                  onClick: () => window.open('/plugins/dsh-sandbox/audit/export', '_blank'),
                }, '导出'),
                h('button', {
                  type: 'button', className: 'sbx-btn ghost sm',
                  onClick: clearAudit,
                }, confirmClear ? '确认清除' : '清除')),
              model.audit.length
                ? h('div', { className: 'sbx-audit' }, model.audit.slice(0, 8).map((entry, index) =>
                    h(AuditRow, { key: `${entry.at}-${index}`, entry })))
                : h('div', { className: 'sbx-empty' }, '暂无记录：工作目录之外的路径引用会出现在这里。'))),

          h('footer', { className: 'sbx-foot' },
            h('button', { type: 'button', className: 'sbx-btn ghost', onClick: load }, '刷新'),
            h('button', {
              type: 'button', className: 'sbx-btn ghost',
              onClick: () => request('/plugins/dsh-sandbox/open-config', { method: 'POST' }).catch(() => {}),
            }, '配置文件'),
            h('span', { className: 'grow', title: model.configPath }, model.online ? '执行器在线' : '执行器离线'))))

      function addRoot() {
        const value = draft.trim()
        if (!value) return
        if (!/^[A-Za-z]:[\\/]/.test(value) && !value.startsWith('\\\\')) {
          setNotice('请输入绝对路径，例如 D:\\projects 或 \\\\server\\share。')
          return
        }
        setDraft('')
        post('/plugins/dsh-sandbox/config', { extraRoots: [...model.extraRoots, value] })
      }

      function addKeyword() {
        const value = kwDraft.trim()
        if (!value) return
        setKwDraft('')
        post('/plugins/dsh-sandbox/config', { blockedTools: [...model.blockedTools, value] })
      }

      async function clearAudit() {
        if (!confirmClear) {
          setConfirmClear(true)
          setNotice('再点一次「确认清除」会删掉全部越权记录，不可恢复。')
          return
        }
        setConfirmClear(false)
        setNotice(null)
        await post('/plugins/dsh-sandbox/audit/clear', {})
      }
    }

    // ── settings page ───────────────────────────────────────────────────────
    function SandboxSettingsPage() {
      const { state, setState, error, load } = useSandboxState()
      const [busy, setBusy] = React.useState(false)
      const [notice, setNotice] = React.useState(null)
      const [draft, setDraft] = React.useState('')
      const [kwDraft, setKwDraft] = React.useState('')
      const [confirmClear, setConfirmClear] = React.useState(false)
      const model = modelOf(state)

      async function post(path, body) {
        setBusy(true)
        setNotice(null)
        try {
          const next = await request(path, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(body),
          })
          setState((previous) => ({ ...(previous || {}), ...next }))
        } catch (err) {
          setNotice(err instanceof Error ? err.message : String(err))
        } finally {
          setBusy(false)
        }
      }

      function addRoot() {
        const value = draft.trim()
        if (!value) return
        if (!/^[A-Za-z]:[\\/]/.test(value) && !value.startsWith('\\\\')) {
          setNotice('请输入绝对路径，例如 D:\\projects 或 \\\\server\\share。')
          return
        }
        setDraft('')
        post('/plugins/dsh-sandbox/config', { extraRoots: [...model.extraRoots, value] })
      }

      function addKeyword() {
        const value = kwDraft.trim()
        if (!value) return
        setKwDraft('')
        post('/plugins/dsh-sandbox/config', { blockedTools: [...model.blockedTools, value] })
      }

      async function clearAudit() {
        if (!confirmClear) {
          setConfirmClear(true)
          setNotice('再点一次「确认清除」会删掉全部越权记录，不可恢复。')
          return
        }
        setConfirmClear(false)
        setNotice(null)
        await post('/plugins/dsh-sandbox/audit/clear', {})
      }

      return h('div', { className: 'sbx-page' },
        h('style', { key: 'sbx-css', 'data-dshsb': '1' }, CSS),
        h('div', { className: 'sbx-page-head' },
          h('div', null,
            h('div', { className: 'sbx-page-title' }, '沙箱'),
            h('div', { className: 'sbx-page-sub' }, '控制 pwsh 的 Windows AppContainer 执行环境。'))),

        error ? h('div', { className: 'sbx-err' }, error) : null,

        h('div', { className: 'sbx-card sbx-hero-card' },
          h('span', { className: 'sbx-watermark', 'aria-hidden': 'true' }, h(Shield)),
          h('div', { className: 'sbx-card-h' }, '运行状态'),
          h('div', { className: 'sbx-hero-word' },
            h('i', { className: 'sbx-dot sbx-tone-' + model.tone }), model.word),
          h('div', { className: 'sbx-hero-line' }, model.line),
          model.warnings.length ? h('div', { className: 'sbx-err' }, model.warnings.join(' / ')) : null,
          h('div', { className: 'sbx-metrics sbx-metrics-inline' },
            h(Metric, { value: model.commands, label: '本次执行' }),
            h(Metric, { value: model.audit.length, label: '越权记录' }),
            h(Metric, { value: model.extraRoots.length, label: '额外目录' }))),

        h('div', { className: 'sbx-card' },
          h('div', { className: 'sbx-card-h' }, '屏幕防护', h('span', { className: 'sbx-hint' }, '唯一需要手动开启的一项')),
          h('div', { className: 'sbx-protect' },
            h('div', { className: 'sbx-protect-copy' },
              h('strong', null, model.protection.active ? '已开启' : model.protection.requested ? '正在建立' : '已关闭'),
              h('span', null, model.protection.active
                ? '沙箱进程运行在私有桌面上，截屏与桌面读取被隔离。'
                : '桌面截屏在沙箱内仍可用。开启时会弹出一次管理员授权，并出现一个需要保持打开的窗口。')),
            h('button', {
              type: 'button',
              className: 'sbx-btn' + (model.protection.active ? '' : ' primary'),
              disabled: busy || (model.protection.keeperInstalled === false && !model.protection.active),
              onClick: () => post('/plugins/dsh-sandbox/desktop', { action: model.protection.active ? 'stop' : 'start' }),
            }, model.protection.active ? '关闭防护' : '启动防护')),
          h('div', { className: 'sbx-sub' },
            h('span', null, `守护窗口 ${boolText(model.protection.keeperRunning, '运行中', '未运行')}`),
            h('span', null, model.protection.keeperInstalled ? '程序就绪' : '守护程序缺失'))),

        h('div', { className: 'sbx-card' },
          h('div', { className: 'sbx-card-h' }, '允许访问的目录'),
          h(RootRow, { path: model.working || '（尚未执行命令）' }),
          model.extraRoots.map((root) => h(RootRow, {
            key: root,
            path: root,
            removable: true,
            onRemove: () => post('/plugins/dsh-sandbox/config', {
              extraRoots: model.extraRoots.filter((item) => item !== root),
            }),
          })),
          h('div', { className: 'sbx-add' },
            h('input', {
              value: draft,
              placeholder: 'D:\\projects 或 \\\\server\\share',
              onChange: (event) => setDraft(event.target.value),
              onKeyDown: (event) => { if (event.key === 'Enter' && draft.trim()) addRoot() },
            }),
            h('button', { type: 'button', className: 'sbx-btn', disabled: busy || !draft.trim(), onClick: addRoot }, '添加')),
          h('div', { className: 'sbx-sub' }, h('span', null, '额外目录写入配置后，执行器在下一条命令生效。')),
          notice ? h('div', { className: 'sbx-err' }, notice) : null),

        h('div', { className: 'sbx-card' },
          h('div', { className: 'sbx-card-h' }, '拦截关键词', h('span', { className: 'sbx-hint' }, '命中工具名或命令文本即拒绝')),
          model.blockedTools.length
            ? model.blockedTools.map((keyword) => h('div', { className: 'sbx-root', key: keyword },
                h('span', { className: 'path' }, keyword),
                h('button', {
                  type: 'button', className: 'sbx-chip-x', title: '移除',
                  onClick: () => post('/plugins/dsh-sandbox/config', {
                    blockedTools: model.blockedTools.filter((item) => item !== keyword),
                  }),
                }, '×')))
            : h('div', { className: 'sbx-empty' }, '暂无关键词：当前不做任何文本拦截。'),
          h('div', { className: 'sbx-add' },
            h('input', {
              value: kwDraft,
              placeholder: '例如 screenshot',
              onChange: (event) => setKwDraft(event.target.value),
              onKeyDown: (event) => { if (event.key === 'Enter' && kwDraft.trim()) addKeyword() },
            }),
            h('button', { type: 'button', className: 'sbx-btn', disabled: busy || !kwDraft.trim(), onClick: addKeyword }, '添加')),
          h('div', { className: 'sbx-sub' }, h('span', null, '这是粗粒度的文本过滤，不是安全边界：目录与桌面由内核强制。'))),

        h('div', { className: 'sbx-card' },
          h('div', { className: 'sbx-card-h' }, '越权记录', h('span', { className: 'sbx-hint' }, '按命令行推断，非内核确认'),
            h('span', { className: 'sbx-spacer' }),
            h('button', {
              type: 'button', className: 'sbx-btn ghost sm',
              onClick: () => window.open('/plugins/dsh-sandbox/audit/export', '_blank'),
            }, '导出'),
            h('button', {
              type: 'button', className: 'sbx-btn ghost sm',
              onClick: clearAudit,
            }, confirmClear ? '确认清除' : '清除')),
          model.audit.length
            ? h('div', { className: 'sbx-audit' }, model.audit.slice(0, 10).map((entry, index) =>
                h(AuditRow, { key: `${entry.at}-${index}`, entry })))
            : h('div', { className: 'sbx-empty' }, '暂无记录：工作目录之外的路径引用会出现在这里。')),

        h('div', { className: 'sbx-card' },
          h('div', { className: 'sbx-card-h' }, '运行信息'),
          h('div', { className: 'sbx-row' }, h('span', { className: 'sbx-row-k' }, '执行器'),
            h('span', { className: 'sbx-row-v', title: model.executorPath }, model.executorPath || '—')),
          h('div', { className: 'sbx-row' }, h('span', { className: 'sbx-row-k' }, '配置文件'),
            h('span', { className: 'sbx-row-v', title: model.configPath }, model.configPath || '—')),
          h('div', { className: 'sbx-row' }, h('span', { className: 'sbx-row-k' }, '网络'),
            h('span', { className: 'sbx-row-v' }, model.network ? '经本机回环代理' : '已禁用')),
          h('div', { className: 'sbx-actions' },
            h('button', { type: 'button', className: 'sbx-btn', onClick: load }, '刷新'),
            h('button', {
              type: 'button', className: 'sbx-btn',
              onClick: () => request('/plugins/dsh-sandbox/open-config', { method: 'POST' }).catch(() => {}),
            }, '打开配置文件'))))
    }

    function SandboxSectionIcon() {
      return h('span', { className: 'sbx-navicon' },
        h('style', { key: 'sbx-css', 'data-dshsb': '1' }, CSS),
        h(Shield))
    }


    function SandboxBadge() {
      const { state } = useSandboxState()
      const model = modelOf(state)
      return h('button', {
        type: 'button',
        className: 'sbx-badge',
        title: '打开沙箱控制台',
        onClick: () => consoleStore.toggle(),
      },
        h('i', { className: 'sbx-dot sbx-tone-' + model.tone }),
        h('style', { key: 'sbx-css', 'data-dshsb': '1' }, CSS),
        h('span', null, '沙箱'))
    }

    // ── composer button ─────────────────────────────────────────────────────
    function SandboxButton() {
      const open = useConsoleOpen()
      return h('button', {
        type: 'button',
        className: 'sbx-round',
        title: open ? '收起沙箱控制台' : '打开沙箱控制台',
        'aria-label': '沙箱控制台',
        onClick: () => consoleStore.toggle(),
      },
        h(Shield),
        h('style', { key: 'sbx-css', 'data-dshsb': '1' }, CSS),
        h('i', { className: 'sbx-dot sbx-tone-ok' }))
    }

    return {
      inject: ['slots'],
      apply(ctx) {
        ctx.slots.inject('shell.overlay', () => ctx.slots.register({
          name: 'shell.overlay',
          id: 'sandbox-console',
          order: 0,
        }, SandboxConsole))
        ctx.slots.inject('settings.section', () => ctx.slots.register({
          name: 'settings.section',
          id: 'sandbox',
          order: -100,
          label: () => '沙箱',
        }, SandboxSettingsPage))
        ctx.slots.inject('settings.section.icon', () => ctx.slots.register({
          name: 'settings.section.icon',
          id: 'sandbox',
          order: -100,
        }, SandboxSectionIcon))
        ctx.slots.inject('conversation.input.left', () => ctx.slots.register({
          name: 'conversation.input.left',
          id: 'sandbox-control',
          order: 0,
        }, SandboxButton))
        ctx.slots.inject('conversation.session.header.utilities', () => ctx.slots.register({
          name: 'conversation.session.header.utilities',
          id: 'sandbox-badge',
          order: 0,
        }, SandboxBadge))
      },
    }
  },
})
