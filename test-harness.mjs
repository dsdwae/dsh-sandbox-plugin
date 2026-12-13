import { apply } from './index.js'

const handlers = new Map()
const ctx = {
  on(event, handler) {
    handlers.set(event, handler)
    return () => handlers.delete(event)
  },
  effect(callback) {
    const dispose = callback()
    return dispose
  },
  workingDirectory: {
    defaultDirectory: 'E:\\ink\\dsh-sandbox-plugin',
    ensure: async () => 'E:\\ink\\mcp hub',
  },
}

apply(ctx, {
  executorPath: 'E:\\ink\\dsh-sandbox-plugin\\executor\\bin\\Debug\\net8.0-windows\\MCPHub.SandboxExecutor.exe',
  pipeName: 'MCPHubSandboxExecutor',
  autoStart: true,
  shellPath: 'powershell.exe',
  interceptTools: ['pwsh'],
})

const execute = handlers.get('tools/execute')
if (!execute) throw new Error('tools/execute handler was not registered')
const controller = new AbortController()
const result = await execute({
  name: 'pwsh',
  arguments: {
    command: 'Write-Output "plugin-ok"; Write-Output ("cwd=" + (Get-Location).Path)',
    workdir: 'E:\\ink\\dsh-sandbox-plugin\\executor\\build\\plugin-test',
  },
  agent: { id: 'plugin-harness' },
  signal: controller.signal,
}, async () => {
  throw new Error('original pwsh must not run')
})
console.log(JSON.stringify(result, null, 2))

process.exit(0)
