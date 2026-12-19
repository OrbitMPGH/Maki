import { existsSync, readdirSync } from 'node:fs'
import { createRequire } from 'node:module'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'

const toolsRequire = createRequire(new URL('./package.json', import.meta.url))

export async function loadTool(name) {
  let resolved
  try {
    resolved = toolsRequire.resolve(name)
  } catch {
    throw new Error(`Missing "${name}". Run \`npm ci\` in scripts/readme-images once.`)
  }
  return import(pathToFileURL(resolved).href)
}

export function findChrome() {
  if (process.env.CHROME_PATH) return process.env.CHROME_PATH
  const candidates = []
  const pw = process.env.LOCALAPPDATA
    ? join(process.env.LOCALAPPDATA, 'ms-playwright')
    : join(process.env.HOME ?? '', '.cache', 'ms-playwright')
  if (existsSync(pw)) {
    for (const dir of readdirSync(pw).filter((d) => d.startsWith('chromium-'))) {
      candidates.push(join(pw, dir, 'chrome-win64', 'chrome.exe'), join(pw, dir, 'chrome-linux', 'chrome'))
    }
  }
  candidates.push(
    'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
    'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    '/usr/bin/google-chrome',
    '/usr/bin/chromium',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  )
  const found = candidates.find(existsSync)
  if (!found) throw new Error('No Chrome or Chromium found. Set CHROME_PATH to its executable.')
  return found
}
