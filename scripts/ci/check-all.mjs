#!/usr/bin/env node
// Every check CI runs, in CI's order, from any directory. Stops at the first failure.
// Usage: node scripts/ci/check-all.mjs [--skip-storybook] [--skip-dotnet] [--base <ref>]
import { spawnSync } from 'node:child_process'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const frontend = path.join(root, 'frontend')
const args = process.argv.slice(2)
const skip = (name) => args.includes(`--skip-${name}`)
const baseIndex = args.indexOf('--base')
const baseArgs = baseIndex >= 0 ? ['--base', args[baseIndex + 1]] : []

const steps = [
  !skip('dotnet') && ['Release build, warnings as errors', root, 'dotnet', ['build', '-c', 'Release', '-warnaserror', '-warnnotaserror:NU1901,NU1902,NU1903,NU1904']],
  !skip('dotnet') && ['Release tests', root, 'dotnet', ['test', '-c', 'Release', '--no-build']],
  ['Lint', frontend, 'npm', ['run', 'lint']],
  ['Type-check and build', frontend, 'npm', ['run', 'build']],
  ['Secure-context APIs', frontend, 'npm', ['run', 'check:secure-context']],
  ['Repo conventions', root, 'node', ['scripts/ci/check-conventions.mjs', ...baseArgs]],
  ['Extract catalogues', frontend, 'npx', ['lingui', 'extract', '--clean']],
  ['Server catalogue keys', frontend, 'npm', ['run', 'i18n:check']],
  ['Catalogues committed', root, 'git', ['diff', '--exit-code', '--stat', 'locales']],
  ['Translations sound', frontend, 'npm', ['run', 'i18n:validate']],
  ['English-only eager bundle', frontend, 'npm', ['run', 'i18n:bundle']],
  ['Antigravity rule wrappers', root, 'node', ['scripts/agents/sync-antigravity-rules.mjs', '--check']],
  !skip('storybook') && ['Storybook stories', frontend, 'npm', ['run', 'test-storybook']],
].filter(Boolean)

for (const [name, cwd, cmd, cmdArgs] of steps) {
  console.log(`\n=== ${name}: ${cmd} ${cmdArgs.join(' ')}`)
  const r = spawnSync(cmd, cmdArgs, { cwd, stdio: 'inherit', shell: process.platform === 'win32' })
  if (r.status !== 0) {
    console.error(`\nFAILED: ${name}${name === 'Catalogues committed' ? ' (commit the updated locales/)' : ''}`)
    process.exit(r.status ?? 1)
  }
}
console.log('\nAll CI checks passed.')
