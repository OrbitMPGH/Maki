#!/usr/bin/env node
// The checks CI runs, from any directory, side by side where they don't depend on each other. A step
// that fails doesn't stop the others, so one run shows every failure; steps that need it are skipped.
// Usage: node scripts/ci/check-all.mjs [--skip-storybook] [--skip-dotnet] [--release] [--base <ref>] [--serial]
// --release adds the release PR's settings stamp check. --serial runs one step at a time, which is also
// what a machine with fewer than 12 threads gets. Tests that need libjxl or 7-Zip skip here when those
// are missing; CI provides both and fails such tests instead.
import { spawn } from 'node:child_process'
import { mkdtempSync, writeFileSync } from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const frontend = path.join(root, 'frontend')
const args = process.argv.slice(2)
const skip = (name) => args.includes(`--skip-${name}`)
const baseIndex = args.indexOf('--base')
const baseArgs = baseIndex >= 0 ? ['--base', args[baseIndex + 1]] : []
const serial = args.includes('--serial') || os.availableParallelism() < 12

// `after` names the steps that must pass first. Extracting rewrites every client.po, so whatever reads
// the catalogues waits for it. .NET reads only server.po, which it leaves alone. `yields` steps run at a
// lower priority: the stories wait a limited time for things to appear, and miss it when the .NET tests hold every core.
const steps = [
  { id: 'extract', name: 'Extract catalogues', cwd: frontend, cmd: ['npx', 'lingui', 'extract', '--clean'] },
  !skip('dotnet') && {
    id: 'dotnet-build',
    name: 'Release build, warnings as errors',
    cwd: root,
    cmd: ['dotnet', 'build', '-c', 'Release', '-warnaserror', '-warnnotaserror:NU1901,NU1902,NU1903,NU1904'],
  },
  { id: 'lint', name: 'Lint', cwd: frontend, cmd: ['npm', 'run', 'lint'] },
  { id: 'secure-context', name: 'Secure-context APIs', cwd: frontend, cmd: ['npm', 'run', 'check:secure-context'] },
  { id: 'drift', name: 'UI token and perf drift', cwd: frontend, cmd: ['npm', 'run', 'check:design-drift'] },
  args.includes('--release') && {
    id: 'since',
    name: 'Settings since values stamped',
    cwd: frontend,
    cmd: ['npm', 'run', 'settings:stamp-since', '--', '--check'],
  },
  {
    id: 'conventions',
    name: 'Repo conventions',
    cwd: root,
    cmd: ['node', 'scripts/ci/check-conventions.mjs', ...baseArgs],
    after: ['extract'],
  },
  { id: 'server-keys', name: 'Server catalogue keys', cwd: frontend, cmd: ['npm', 'run', 'i18n:check'], after: ['extract'] },
  {
    id: 'committed',
    name: 'Catalogues committed',
    cwd: root,
    cmd: ['git', 'diff', '--exit-code', '--stat', 'locales'],
    after: ['extract'],
    hint: 'commit the updated locales/',
  },
  { id: 'validate', name: 'Translations sound', cwd: frontend, cmd: ['npm', 'run', 'i18n:validate'], after: ['extract'] },
  { id: 'build', name: 'Type-check and build', cwd: frontend, cmd: ['npm', 'run', 'build'], after: ['extract'] },
  !skip('storybook') && {
    id: 'storybook',
    name: 'Storybook stories',
    cwd: frontend,
    cmd: ['npm', 'run', 'test-storybook'],
    // Two retries, as in CI.
    env: { MAKI_STORY_RETRY: '1' },
    after: ['extract'],
  },
  {
    id: 'unit',
    name: 'Frontend unit tests',
    cwd: frontend,
    // Storybook has 24 browser pages open beside these; sixteen more once left the run hanging.
    cmd: ['npm', 'run', 'test-unit', '--', '--maxWorkers', '4'],
    after: ['extract'],
  },
  { id: 'boot-budget', name: 'Boot bundle budget', cwd: frontend, cmd: ['npm', 'run', 'check:boot-budget'], after: ['build'] },
  { id: 'eager', name: 'English-only eager bundle', cwd: frontend, cmd: ['npm', 'run', 'i18n:bundle'], after: ['build'] },
  !skip('dotnet') && {
    id: 'dotnet-test',
    name: 'Release tests',
    cwd: root,
    cmd: ['dotnet', 'test', '-c', 'Release', '--no-build'],
    after: ['dotnet-build'],
    yields: !skip('storybook'),
  },
].filter(Boolean)

const logs = mkdtempSync(path.join(os.tmpdir(), 'maki-check-all-'))
const startedAt = performance.now()
const seconds = (from) => `${((performance.now() - from) / 1000).toFixed(1)} s`
const running = new Set()
// Far past the slowest step, so only a hung one meets it.
const STEP_LIMIT_MS = 15 * 60_000

function kill(child) {
  if (process.platform === 'win32') spawn('taskkill', ['/pid', String(child.pid), '/t', '/f'], { stdio: 'ignore' })
  else process.kill(-child.pid, 'SIGTERM')
}

for (const signal of ['SIGINT', 'SIGTERM']) {
  process.on(signal, () => {
    for (const child of running) kill(child)
    process.exitCode = 130
    setTimeout(() => process.exit(130), 1000)
  })
}

// Windows children inherit a below-normal priority from the process that starts them.
function start({ cmd, yields }, options) {
  if (!yields || serial) return spawn(cmd[0], cmd.slice(1), options)
  if (process.platform !== 'win32') return spawn('nice', ['-n', '10', ...cmd], options)
  const own = os.getPriority()
  os.setPriority(os.constants.priority.PRIORITY_BELOW_NORMAL)
  try {
    return spawn(cmd[0], cmd.slice(1), options)
  } finally {
    os.setPriority(own)
  }
}

function run(step) {
  const { id, name, cwd, cmd, hint, env } = step
  return new Promise((resolve) => {
    const from = performance.now()
    const output = []
    const child = start(step, {
      cwd,
      stdio: ['ignore', 'pipe', 'pipe'],
      shell: process.platform === 'win32',
      detached: process.platform !== 'win32',
      // Vite compresses the built files on libuv's threads, four unless told otherwise.
      env: { ...process.env, UV_THREADPOOL_SIZE: process.env.UV_THREADPOOL_SIZE ?? '16', ...env },
    })
    running.add(child)
    const limit = setTimeout(() => {
      output.push(Buffer.from(`\nStopped: still running after ${STEP_LIMIT_MS / 60_000} minutes.\n`))
      kill(child)
    }, STEP_LIMIT_MS)
    child.stdout.on('data', (chunk) => output.push(chunk))
    child.stderr.on('data', (chunk) => output.push(chunk))
    child.on('error', (error) => output.push(Buffer.from(`${error}\n`)))
    child.on('close', (code) => {
      running.delete(child)
      clearTimeout(limit)
      const text = Buffer.concat(output)
      writeFileSync(path.join(logs, `${id}.log`), text)
      if (code !== 0) {
        console.error(`\n=== FAILED: ${name}${hint ? ` (${hint})` : ''}, ${seconds(from)}: ${cmd.join(' ')}`)
        process.stderr.write(text)
        console.error(`=== end of ${name}\n`)
      } else {
        console.log(`ok      ${name}, ${seconds(from)}`)
        for (const line of text.toString().match(/^retried x\d+: .*$/gm) ?? []) console.log(`        ${line}`)
      }
      resolve(code === 0)
    })
  })
}

console.log(`${steps.length} checks${serial ? ', one at a time' : ''}. Full output: ${logs}\n`)
const results = new Map()
let last = Promise.resolve()
for (const step of steps) {
  const needs = (step.after ?? []).map((id) => results.get(id))
  if (serial) needs.push(last)
  const result = Promise.all((step.after ?? []).map((id) => results.get(id)))
    .then((passed) => Promise.all(needs).then(() => passed))
    .then((passed) => {
      if (passed.every((r) => r === 'passed')) return run(step).then((ok) => (ok ? 'passed' : 'failed'))
      console.error(`skipped ${step.name}: a step it needs did not pass`)
      return 'skipped'
    })
  results.set(step.id, result)
  last = result
}

const outcomes = await Promise.all(steps.map(async (step) => ({ name: step.name, outcome: await results.get(step.id) })))
const notPassed = outcomes.filter((o) => o.outcome !== 'passed')
if (notPassed.length > 0) {
  console.error(`\nFAILED after ${seconds(startedAt)}:`)
  for (const { name, outcome } of notPassed) console.error(`  ${outcome === 'failed' ? name : `${name} (skipped)`}`)
  process.exitCode = 1
} else {
  console.log(`\nAll CI checks passed in ${seconds(startedAt)}.`)
  if (!skip('dotnet')) {
    console.log('Tests that need libjxl or 7-Zip skip without them; CI requires both (MAKI_REQUIRE_LIBJXL, MAKI_REQUIRE_7ZIP).')
  }
}
