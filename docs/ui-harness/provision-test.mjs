// Proves the self-provisioning path: with an empty DSH_HOME the plugin must
// copy its bundled binaries into <DSH_HOME>/sandbox/executor without any
// installer script, which is what makes `install_bundle <spec>` sufficient.
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { pathToFileURL } from 'node:url'

const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'dshsb-prov-'))
process.env.DSH_HOME = tmp
const mod = await import(pathToFileURL('E:/ink/dsh-sandbox-plugin/index.js').href + `?t=${Date.now()}`)

const target = path.join(tmp, 'sandbox', 'executor')
console.log('target before:', fs.existsSync(target))
const result = mod.ensureExecutorInstalled()
console.log('result:', JSON.stringify(result))
const files = fs.existsSync(target) ? fs.readdirSync(target) : []
console.log('files copied:', files.length)
for (const name of files) console.log('  -', name, fs.statSync(path.join(target, name)).size, 'bytes')

// Second call must be a no-op.
const again = mod.ensureExecutorInstalled()
console.log('second call:', JSON.stringify(again))

fs.rmSync(tmp, { recursive: true, force: true })
console.log('cleaned up')
