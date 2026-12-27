#!/usr/bin/env node
// The checks CI runs, from any directory, side by side where they don't depend on each other. A step
// that fails doesn't stop the others, so one run shows every failure; steps that need it are skipped.
// Usage: node scripts/ci/check-all.mjs [--skip-storybook] [--skip-dotnet] [--release] [--base <ref>] [--serial]
// --release adds the release PR's settings stamp check. --serial runs one step at a time, which is also
// what a machine with fewer than 12 threads gets. Tests that need libjxl or 7-Zip skip here when those
// are missing; CI provides both and fails such tests instead.
import { spawn } from 'node:child_process'
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import { fileURLToPath } from 'node:url'

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..')
const frontend = path.join(root, 'frontend')
const args = process.argv.slice(2)
const skip = (name) => args.includes(`--skip-${name}`)
const baseIndex = args.indexOf('--base')
const baseArgs = baseIndex >= 0 ? ['--base', args[baseIndex + 1]] : []
const cpus = os.availableParallelism()
const serial = args.includes('--serial') || cpus < 12
// Keep total CPU usage around half the machine so interactive desktop work stays smooth while
// avoiding the multi-process oversubscription that slows builds and tests down.
const buildNodes = Math.min(8, Math.max(2, Math.floor(cpus / 2)))
const apiTestThreads = serial
  ? Math.max(2, Math.floor(cpus / 2))
  : Math.min(10, Math.max(4, Math.floor(cpus * (skip('storybook') ? 0.5 : 0.35))))
const testGcHeaps = Math.min(4, Math.max(2, Math.floor(apiTestThreads / 2))).toString(16)
const unitWorkers = Math.min(4, Math.max(2, Math.floor(cpus / 4)))
const uvThreads = String(Math.min(8, Math.max(4, Math.floor(cpus / 2))))

// Discover every test project from Maki.sln so Maki.Api.Tests gets its own CPU-scaled thread cap
// without overriding the smaller assemblies' xunit.runner.json caps upward, and the smaller assemblies
// run one at a time instead of launching six test hosts simultaneously.
const testProjects = [...readFileSync(path.join(root, 'Maki.sln'), 'utf8').matchAll(/"(tests[\\/][^"]+\.csproj)"/g)].map(
  (m) => m[1].replaceAll('\\', '/'),
)
if (!skip('dotnet') && testProjects.length === 0) {
  console.error('No test projects found in Maki.sln')
  process.exit(1)
}
const apiTestProject = testProjects.find((p) => p.endsWith('/Maki.Api.Tests.csproj'))
const otherTestProjects = testProjects.filter((p) => p !== apiTestProject)
const otherTestLimit = Math.min(4, Math.max(1, Math.floor(cpus / 2)))
// Never override a project's xunit.runner.json cap upward; only clamp it down on smaller CPUs.
const capForProject = (project) => {
  try {
    const runner = JSON.parse(readFileSync(path.join(root, path.dirname(project), 'xunit.runner.json'), 'utf8'))
    if (typeof runner.maxParallelThreads === 'number' && runner.maxParallelThreads <= otherTestLimit) return []
  } catch {
    // No xunit.runner.json; apply the CPU-derived limit below.
  }
  return ['--', `xUnit.MaxParallelThreads=${otherTestLimit}`]
}

// `after` names the steps that must pass first, `waitsFor` those that only have to be done. Extracting
// rewrites every client.po, so whatever reads the catalogues waits for it, even when it found them stale.
// .NET reads only server.po, which it leaves alone. All steps run at below-normal OS priority so the
// machine stays responsive; `yields` drops .NET tests one notch further when stories run beside them,
// since stories wait a limited time for things to appear.
const steps = [
  { id: 'extract', name: 'Catalogues up to date', cwd: root, cmd: ['node', 'scripts/i18n/check-extracted.mjs'] },
  !skip('dotnet') && {
    id: 'dotnet-build',
    name: 'Release build, warnings as errors',
    cwd: root,
    cmd: ['dotnet', 'build', '-c', 'Release', `-m:${buildNodes}`, '-warnaserror', '-warnnotaserror:NU1901,NU1902,NU1903,NU1904'],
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
    waitsFor: ['extract'],
  },
  { id: 'server-keys', name: 'Server catalogue keys', cwd: frontend, cmd: ['npm', 'run', 'i18n:check'], waitsFor: ['extract'] },
  { id: 'validate', name: 'Translations sound', cwd: frontend, cmd: ['npm', 'run', 'i18n:validate'], waitsFor: ['extract'] },
  { id: 'build', name: 'Type-check and build', cwd: frontend, cmd: ['npm', 'run', 'build'], waitsFor: ['extract'] },
  !skip('storybook') && {
    id: 'storybook',
    name: 'Storybook stories',
    cwd: frontend,
    cmd: ['npm', 'run', 'test-storybook'],
    // Two retries, as in CI.
    env: { MAKI_STORY_RETRY: '1' },
    waitsFor: ['extract'],
  },
  {
    id: 'unit',
    name: 'Frontend unit tests',
    cwd: frontend,
    // Storybook has up to six browser pages open beside these. Sixteen more beside its former 24 once left the run hanging.
    cmd: ['npm', 'run', 'test-unit', '--', '--maxWorkers', String(unitWorkers)],
    waitsFor: ['extract'],
  },
  { id: 'boot-budget', name: 'Boot bundle budget', cwd: frontend, cmd: ['npm', 'run', 'check:boot-budget'], after: ['build'] },
  { id: 'eager', name: 'English-only eager bundle', cwd: frontend, cmd: ['npm', 'run', 'i18n:bundle'], after: ['build'] },
  !skip('dotnet') && apiTestProject && {
    id: 'dotnet-test-api',
    name: 'Release API tests',
    cwd: root,
    cmd: ['dotnet', 'test', apiTestProject, '-c', 'Release', '--no-build', '--', `xUnit.MaxParallelThreads=${apiTestThreads}`],
    env: { DOTNET_GCHeapCount: testGcHeaps },
    after: ['dotnet-build'],
    yields: !serial && !skip('storybook'),
  },
  !skip('dotnet') && otherTestProjects.length > 0 && {
    id: 'dotnet-test-other',
    name: 'Release core and host tests',
    cwd: root,
    // Run the remaining test projects one by one so their five test hosts do not contend with each other.
    cmds: otherTestProjects.map((project) => ['dotnet', 'test', project, '-c', 'Release', '--no-build', ...capForProject(project)]),
    after: ['dotnet-build'],
    yields: !serial && !skip('storybook'),
  },
].filter(Boolean)

const logs = mkdtempSync(path.join(os.tmpdir(), 'maki-check-all-'))
const startedAt = performance.now()
const seconds = (from) => `${((performance.now() - from) / 1000).toFixed(1)} s`
const running = new Set()
// Far past the slowest step, so only a hung one meets it.
const STEP_LIMIT_MS = 15 * 60_000

function kill(child) {
  if (process.platform === 'win32') {
    spawn('taskkill', ['/pid', String(child.pid), '/t', '/f'], { stdio: 'ignore' })
    return
  }
  const signal = (name) => {
    try {
      process.kill(-child.pid, name)
    } catch {
      // It has already exited, or never started.
    }
  }
  signal('SIGTERM')
  // A step that is already hung may not get through its own shutdown.
  setTimeout(() => signal('SIGKILL'), 10_000).unref()
}

// Killed steps count as done, so without the flag the steps waiting for them would start.
let stopping = false
for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP']) {
  process.on(signal, () => {
    stopping = true
    for (const child of running) kill(child)
    process.exitCode = 130
    setTimeout(() => process.exit(130), 1000)
  })
}

// Run every check at below-normal priority so the desktop stays responsive; steps marked `yields`
// drop another notch (`nice -n 15` on POSIX, `PRIORITY_LOW` on Windows) so Storybook never misses
// timeouts beside .NET tests. Windows children inherit the spawning process's priority class.
function start({ cmd, yields }, options) {
  if (process.platform !== 'win32') return spawn('nice', ['-n', yields ? '15' : '10', ...cmd], options)
  const own = os.getPriority()
  os.setPriority(yields ? os.constants.priority.PRIORITY_LOW : os.constants.priority.PRIORITY_BELOW_NORMAL)
  try {
    return spawn(cmd[0], cmd.slice(1), options)
  } finally {
    os.setPriority(own)
  }
}

async function run(step) {
  const { id, name, cwd, cmd, cmds, env, yields } = step
  const commands = cmds ?? [cmd]
  const from = performance.now()
  const output = []
  let active = null
  let timedOut = false
  let ok = true
  const limit = setTimeout(() => {
    timedOut = true
    output.push(Buffer.from(`\nStopped: still running after ${STEP_LIMIT_MS / 60_000} minutes.\n`))
    if (active) kill(active)
  }, STEP_LIMIT_MS)

  for (const current of commands) {
    if (stopping || timedOut) {
      ok = false
      break
    }
    const code = await new Promise((resolve) => {
      const child = start({ cmd: current, yields }, {
        cwd,
        stdio: ['ignore', 'pipe', 'pipe'],
        shell: process.platform === 'win32',
        detached: process.platform !== 'win32',
        // Vite compresses the built files on libuv's threads, four unless told otherwise.
        env: { ...process.env, UV_THREADPOOL_SIZE: process.env.UV_THREADPOOL_SIZE ?? uvThreads, ...env },
      })
      active = child
      running.add(child)
      child.stdout.on('data', (chunk) => output.push(chunk))
      child.stderr.on('data', (chunk) => output.push(chunk))
      child.on('error', (error) => output.push(Buffer.from(`${error}\n`)))
      child.on('close', (exitCode) => {
        running.delete(child)
        active = null
        resolve(exitCode)
      })
    })
    if (code !== 0) ok = false
  }

  clearTimeout(limit)
  const text = Buffer.concat(output)
  writeFileSync(path.join(logs, `${id}.log`), text)
  if (!ok) {
    const shown = commands.length === 1 ? commands[0].join(' ') : `${commands.length} commands`
    console.error(`\n=== FAILED: ${name}, ${seconds(from)}: ${shown}`)
    process.stderr.write(text)
    console.error(`=== end of ${name}\n`)
  } else {
    console.log(`ok      ${name}, ${seconds(from)}`)
    for (const line of text.toString().match(/^( ↻ |The catalogues are up to date but not committed).*$/gm) ?? []) console.log(`        ${line}`)
  }
  return ok
}

console.log(`${steps.length} checks${serial ? ', one at a time' : ''}. Full output: ${logs}\n`)
const results = new Map()
let last = Promise.resolve()
for (const step of steps) {
  const waits = (step.waitsFor ?? []).map((id) => results.get(id))
  if (serial) waits.push(last)
  const result = Promise.all((step.after ?? []).map((id) => results.get(id)))
    .then((passed) => Promise.all(waits).then(() => passed))
    .then((passed) => {
      if (stopping) return 'skipped'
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
