import { spawn } from 'node:child_process'
const exe = 'E:\\ink\\dsh-sandbox-plugin\\executor\\bin\\Debug\\net8.0-windows\\MCPHub.SandboxExecutor.exe'
const child = spawn(exe, [], { stdio: 'inherit', windowsHide: true })
child.on('error', e => console.error('spawn error', e))
child.on('exit', (code, sig) => console.error('exit', code, sig))
setTimeout(() => { console.error('child pid', child.pid); child.kill() }, 4000)