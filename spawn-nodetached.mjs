import { spawn } from 'node:child_process'
const exe = 'E:\\ink\\dsh-sandbox-plugin\\executor\\bin\\Debug\\net8.0-windows\\MCPHub.SandboxExecutor.exe'
const child = spawn(exe, [], { detached: false, stdio: 'ignore', windowsHide: true })
child.on('error', e => console.error('spawn error', e.message))
child.on('exit', (code, sig) => console.error('exit', code, sig))
setTimeout(() => { console.error('pid=' + child.pid); }, 3000)