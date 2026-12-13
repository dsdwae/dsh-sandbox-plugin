// Minimal React-compatible runtime, just enough to mount a DSH client plugin
// component headlessly for visual verification. Not a general renderer: state
// lives per component path, effects run once per instance on mount, and a state
// change re-renders the whole root.
(function () {
  const instances = new Map() // path -> { states: [], mounted: false }
  const pendingEffects = []
  let rootContainer = null
  let rootVNode = null
  let renderScheduled = false

  function flatten(children) {
    const out = []
    for (const child of children) {
      if (Array.isArray(child)) out.push(...flatten(child))
      else if (child !== null && child !== undefined && child !== false && child !== true) out.push(child)
    }
    return out
  }

  function createElement(type, props, ...children) {
    const merged = Object.assign({}, props || {})
    const kids = children.length ? flatten(children) : flatten([merged.children])
    return { type, props: merged, children: kids }
  }

  function Fragment(props) {
    return props.children
  }

  function pathFor(parent, index) {
    return parent ? `${parent}/${index}` : `root${index}`
  }

  let currentPath = null
  let currentCursor = 0

  function instanceAt(path) {
    let inst = instances.get(path)
    if (!inst) {
      inst = { states: [], mounted: false }
      instances.set(path, inst)
    }
    return inst
  }

  function useState(initial) {
    const inst = instanceAt(currentPath)
    const index = currentCursor++
    if (!(index in inst.states)) inst.states[index] = typeof initial === 'function' ? initial() : initial
    const setter = (value) => {
      const next = typeof value === 'function' ? value(inst.states[index]) : value
      if (Object.is(next, inst.states[index])) return
      inst.states[index] = next
      scheduleRender()
    }
    return [inst.states[index], setter]
  }

  function useEffect(fn) {
    const inst = instanceAt(currentPath)
    if (!inst.mounted) pendingEffects.push(fn)
  }

  function useCallback(fn) {
    return fn
  }

  function useRef(initial) {
    const inst = instanceAt(currentPath)
    const index = currentCursor++
    if (!inst.refs) inst.refs = []
    if (!(index in inst.refs)) inst.refs[index] = { current: initial }
    return inst.refs[index]
  }

  const SVG_NS = 'http://www.w3.org/2000/svg'

  function createDom(vnode, path, namespace) {
    if (vnode === null || vnode === undefined || vnode === false || vnode === true) return document.createTextNode('')
    if (typeof vnode === 'string' || typeof vnode === 'number') return document.createTextNode(String(vnode))
    if (Array.isArray(vnode)) {
      const frag = document.createDocumentFragment()
      vnode.forEach((child, index) => frag.appendChild(createDom(child, pathFor(path, index), namespace)))
      return frag
    }
    if (typeof vnode.type === 'function') {
      const previousPath = currentPath
      const previousCursor = currentCursor
      currentPath = path
      currentCursor = 0
      let output
      try {
        output = vnode.type(Object.assign({}, vnode.props, { children: vnode.children }))
      } finally {
        currentPath = previousPath
        currentCursor = previousCursor
      }
      return createDom(output, path, namespace)
    }
    const isSvg = vnode.type === 'svg'
    const ns = isSvg ? SVG_NS : namespace
    const el = ns ? document.createElementNS(ns, vnode.type) : document.createElement(vnode.type)
    for (const [key, value] of Object.entries(vnode.props)) {
      if (key === 'children' || value === null || value === undefined) continue
      if (key === 'className') el.setAttribute('class', value)
      else if (key === 'style' && typeof value === 'object') Object.assign(el.style, value)
      else if (key.startsWith('on') && typeof value === 'function') el.addEventListener(key.slice(2).toLowerCase(), value)
      else if (key === 'viewBox') el.setAttribute('viewBox', value)
      else if (value === true) el.setAttribute(key, '')
      else el.setAttribute(key.replace(/[A-Z]/g, (m) => '-' + m.toLowerCase()), String(value))
    }
    vnode.children.forEach((child, index) => el.appendChild(createDom(child, pathFor(path, index), ns)))
    return el
  }

  function renderNow() {
    if (!rootContainer || !rootVNode) return
    const frag = createDom(rootVNode, '')
    rootContainer.replaceChildren(frag)
    while (pendingEffects.length) {
      const fn = pendingEffects.shift()
      try {
        fn()
      } catch (error) {
        console.error('[shim] effect failed:', error)
      }
    }
    const marked = rootVNode
    // Mark every instance that rendered as mounted so its effects stop queueing.
    for (const inst of instances.values()) inst.mounted = true
    void marked
  }

  function scheduleRender() {
    if (renderScheduled) return
    renderScheduled = true
    setTimeout(() => {
      renderScheduled = false
      renderNow()
    }, 0)
  }

  function mount(vnode, container) {
    rootVNode = vnode
    rootContainer = container
    renderNow()
  }

  window.React = {
    createElement,
    Fragment,
    useState,
    useEffect,
    useCallback,
    useRef,
    mount,
  }
})()
