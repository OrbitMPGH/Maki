// Guards against raw secure-context-only browser APIs and Mantine clipboard helpers outside their
// HTTP-safe wrappers (browsers leave these APIs undefined on plain HTTP LAN addresses).
import { readdirSync, readFileSync } from 'node:fs'
import { join, relative, sep } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = join(fileURLToPath(new URL('.', import.meta.url)), '..', '..', 'frontend', 'src')
const banned = [
  [/\bcrypto\.randomUUID\b/, "randomUUID() from 'lib/uuid'", 'lib/uuid.ts'],
  [/\bnavigator\.clipboard\b/, "copyText() from 'lib/clipboard'", 'lib/clipboard.ts'],
  [/\bnavigator\.wakeLock\b/, "requestWakeLock() from 'lib/wakeLock'", 'lib/wakeLock.ts'],
  [/\bcrypto\.subtle\b/, 'a JS fallback, subtle is undefined outside secure contexts', null],
  [/\bnavigator\.serviceWorker\b/, "the helpers in 'lib/pwa/serviceWorker'", 'lib/pwa/'],
  [/\bcaches\./, "the helpers in 'lib/pwa/cache'", 'lib/pwa/'],
  [/\b(?:PushManager|pushManager)\b/, "the helpers in 'lib/pwa/push'", 'lib/pwa/'],
  [/\bnavigator\.storage\b/, "the helpers in 'lib/pwa/storage'", 'lib/pwa/'],
  [/\bNotification\.(?:permission|requestPermission|maxActions)\b|\bnew Notification\(/, "the helpers in 'lib/pwa/push'", 'lib/pwa/', 'Notification'],
]
const bannedImports = [['CopyButton', '@mantine/core'], ['useClipboard', '@mantine/hooks']]
const importBlock = /import\s+(?:type\s+)?\{([^}]*)\}\s*from\s*['"](@mantine\/[\w-]+)['"]/g

const files = []
const walk = (dir) => {
  for (const e of readdirSync(dir, { withFileTypes: true })) {
    const p = join(dir, e.name)
    if (e.isDirectory()) walk(p)
    else if (/\.(ts|tsx)$/.test(e.name)) files.push(p)
  }
}
walk(root)

const failures = []
for (const file of files) {
  const rel = relative(root, file).split(sep).join('/')
  if (rel.startsWith('sw/')) continue
  const source = readFileSync(file, 'utf8')
  for (const match of source.matchAll(importBlock)) {
    const names = match[1].split(',').map((n) => n.trim().split(/\s+as\s+/)[0].replace(/^type\s+/, ''))
    for (const [name, from] of bannedImports) {
      if (match[2] === from && names.includes(name)) {
        const line = source.slice(0, match.index).split('\n').length
        failures.push(`frontend/src/${rel}:${line}: ${name} from ${from} copies nothing over plain HTTP. Use useCopyText() from 'components/ui/useCopyText'.`)
      }
    }
  }
  source.split('\n').forEach((line, i) => {
    if (/^\s*(\/\/|\*|\/\*)/.test(line)) return
    for (const [pattern, use, home, name] of banned) {
      if ((home && rel.startsWith(home)) || !pattern.test(line)) continue
      failures.push(`frontend/src/${rel}:${i + 1}: ${name ?? pattern.source.replace(/\\b/g, '').replace(/\\\./g, '.')} is undefined over plain HTTP. Use ${use}.`)
    }
  })
}

if (failures.length) { console.error(failures.join('\n')); process.exit(1) }
console.log('No secure-context-only APIs outside their helpers.')
