#!/usr/bin/env node
// The checks CI runs, in CI's order, from any directory. Stops at the first failure.
// Usage: node scripts/ci/check-all.mjs [--skip-storybook] [--skip-dotnet] [--release] [--base <ref>]
// --release adds the release PR's settings stamp check. Tests that need libjxl or 7-Zip skip here
// when those are missing; CI provides both and fails such tests instead.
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
  ['Secure-context APIs', frontend, 'npm', ['run', 'check:secure-context']],
  ['UI token and perf drift', frontend, 'npm', ['run', 'check:design-drift']],
  ['Type-check and build', frontend, 'npm', ['run', 'build']],
  ['Boot bundle budget', frontend, 'npm', ['run', 'check:boot-budget']],
  args.includes('--release') && ['Settings since values stamped', frontend, 'npm', ['run', 'settings:stamp-since', '--', '--check']],
  ['Repo conventions', root, 'node', ['scripts/ci/check-conventions.mjs', ...baseArgs]],
  ['Extract catalogues', frontend, 'npx', ['lingui', 'extract', '--clean']],
  ['Server catalogue keys', frontend, 'npm', ['run', 'i18n:check']],
  ['Catalogues committed', root, 'git', ['diff', '--exit-code', '--stat', 'locales']],
  ['Translations sound', frontend, 'npm', ['run', 'i18n:validate']],
  ['English-only eager bundle', frontend, 'npm', ['run', 'i18n:bundle']],
  ['Frontend unit tests', frontend, 'npm', ['run', 'test-unit']],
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
if (!skip('dotnet')) console.log('Tests that need libjxl or 7-Zip skip without them; CI requires both (MAKI_REQUIRE_LIBJXL, MAKI_REQUIRE_7ZIP).')
