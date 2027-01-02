import { existsSync, readdirSync } from 'node:fs'
import { join } from 'node:path'

export function findChrome() {
  if (process.env.CHROME_PATH) return process.env.CHROME_PATH

  const candidates = []
  const playwright = process.env.LOCALAPPDATA
    ? join(process.env.LOCALAPPDATA, 'ms-playwright')
    : join(process.env.HOME ?? '', '.cache', 'ms-playwright')
  if (existsSync(playwright)) {
    const newest = (prefix) =>
      readdirSync(playwright)
        .filter((d) => d.startsWith(prefix) && /^\d+$/.test(d.slice(prefix.length)))
        .sort((a, b) => b.slice(prefix.length) - a.slice(prefix.length))
    // The headless shell comes first: on Windows, full Chrome tries a blank account password on each new profile,
    // and enough runs in a row lock the user out of Windows.
    for (const dir of newest('chromium_headless_shell-')) {
      candidates.push(
        join(playwright, dir, 'chrome-headless-shell-win64', 'chrome-headless-shell.exe'),
        join(playwright, dir, 'chrome-headless-shell-linux64', 'chrome-headless-shell'),
        join(playwright, dir, 'chrome-linux', 'headless_shell'),
      )
    }
    for (const dir of newest('chromium-')) {
      candidates.push(
        join(playwright, dir, 'chrome-win64', 'chrome.exe'),
        join(playwright, dir, 'chrome-linux', 'chrome'),
      )
    }
  }
  candidates.push(
    'C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe',
    'C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe',
    '/usr/bin/google-chrome',
    '/usr/bin/chromium',
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  )

  const found = candidates.find((p) => existsSync(p))
  if (!found) throw new Error('No Chrome or Chromium found. Set CHROME_PATH to its executable.')
  return found
}
