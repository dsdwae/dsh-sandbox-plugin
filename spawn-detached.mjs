import { spawn } from 'node:child_process'
const exe = 'E:\\ink\\dsh-sandbox-plugin\\executor\\bin\\Debug\\net8.0-windows\\MCPHub.SandboxExecutor.exe'
const child = spawn(exe, [], { detached: true, stdio: 'ignore', windowsHide: true, cwd: 'E:\\ink\\dsh-sandbox-plugin\\executor\\bin\\Debug\\net8.0-windows' })
child.unref()
child.on('error', e => console.error('spawn error', e.message))
setTimeout(() => { console.error('pid=' + child.pid); }, 3000)