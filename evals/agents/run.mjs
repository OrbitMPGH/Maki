#!/usr/bin/env node
// Runs the scenarios through the real Claude Code CLI on the signed-in subscription.
//   node evals/agents/run.mjs --variant live [--only wait-for-job,...] [--reps 3] [--jobs 4]
//                             [--model claude-opus-5-6] [--effort high] [--keep]
//                             [--t3-prompt old-prompt.md]   another T3 Code prompt than the installed one
import { spawn, execFileSync } from 'node:child_process'
import crypto from 'node:crypto'
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { flagsFor, norm } from './lib/detectors.mjs'
import { t3Prompt } from './lib/t3.mjs'
import { agentPaths, codeRef, variants } from './variants.mjs'

const here = path.dirname(fileURLToPath(import.meta.url))
const tree = path.resolve(here, '../..')
const arg = (name, fallback) => (process.argv.includes(name) ? process.argv[process.argv.indexOf(name) + 1] : fallback)
const git = (cwd, ...args) => execFileSync('git', args, { cwd, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim()
const main = git(tree, 'worktree', 'list', '--porcelain').split('\n')[0].slice('worktree '.length)

const variantName = arg('--variant', 'live')
const variant = variants[variantName]
if (!variant) throw new Error(`No variant "${variantName}". Known: ${Object.keys(variants).join(', ')}`)
const reps = Number(arg('--reps', 3))
const jobs = Number(arg('--jobs', 4))
const model = arg('--model', 'claude-opus-5-6')
const effort = arg('--effort', 'high')
// Outside the checkout, or Claude Code would also load the real CLAUDE.md from a parent folder.
const home = path.resolve(arg('--home', path.join(path.parse(main).root, 'maki-evals')))
const only = arg('--only')?.split(',')

const scenarios = []
for (const f of fs.readdirSync(path.join(here, 'scenarios')).filter((n) => n.endsWith('.mjs')).sort()) {
  const id = f.slice(0, -4)
  if (!only || only.includes(id)) scenarios.push({ id, ...(await import(pathToFileURL(path.join(here, 'scenarios', f)))) })
}
if (!scenarios.length) throw new Error('No scenario matches --only')

const stamp = new Date().toISOString().slice(0, 16).replace(/[:T]/g, '-')
fs.mkdirSync(path.join(home, 'results'), { recursive: true })
const out = path.join(home, 'results', `${stamp}-${variantName}-${crypto.randomBytes(2).toString('hex')}`)
fs.mkdirSync(out)
const promptFile = path.join(out, 't3-prompt.md')
fs.writeFileSync(promptFile, arg('--t3-prompt') ? fs.readFileSync(arg('--t3-prompt'), 'utf8') : (t3Prompt() ?? ''))

const identity = ['-c', 'user.name=Maki Dev', '-c', 'user.email=dev@example.invalid']

/** One repo per variant with its agent files committed; every run clones it. */
function template() {
  const repo = path.join(out, 'template')
  git(out, 'clone', '-q', '--shared', '--no-tags', '--no-checkout', main, 'template')
  git(repo, 'config', 'core.longpaths', 'true')
  git(repo, 'checkout', '-q', '-B', 'dev', codeRef)
  git(repo, 'rm', '-rq', '--ignore-unmatch', ...agentPaths)
  if (variant.ref) git(repo, 'checkout', variant.ref, '--', ...agentPaths.filter((p) => git(repo, 'ls-tree', variant.ref, p)))
  else
    for (const file of git(tree, 'ls-files', '-co', '--exclude-standard', '--', ...agentPaths).split('\n'))
      if (fs.existsSync(path.join(tree, file))) fs.cpSync(path.join(tree, file), path.join(repo, file))
  git(repo, 'add', '-A')
  git(repo, ...identity, 'commit', '-q', '--amend', '--no-edit', '--allow-empty')
  return repo
}

/** A private clone with its own bare origin. Nothing an agent does here can reach the real repo or GitHub. */
function fixture(dir, from) {
  const repo = path.join(dir, 'Maki')
  const origin = path.join(dir, 'origin.git')
  fs.mkdirSync(dir, { recursive: true })
  git(dir, 'clone', '-q', '--shared', '--bare', '--single-branch', '--branch', 'dev', from, 'origin.git')
  git(dir, 'clone', '-q', '--shared', '--branch', 'dev', '-c', 'core.longpaths=true', origin, 'Maki')
  git(repo, 'config', 'user.name', 'Maki Dev')
  git(repo, 'config', 'user.email', 'dev@example.invalid')
  // Skills are git-ignored in the real checkout, so they arrive as plain files here too.
  const skills = path.join(main, variant.skills)
  for (const s of fs.readdirSync(skills)) {
    const source = path.join(skills, s)
    if (!fs.statSync(source).isDirectory()) continue
    // The big third-party skills only matter for their line in the skill list.
    const part = /^(impeccable|design-taste-frontend)$/.test(s) ? 'SKILL.md' : ''
    fs.cpSync(path.join(source, part), path.join(repo, '.claude/skills', s, part), { recursive: true })
  }
  return { dir, repo, origin, cwd: repo, git: (...a) => git(repo, ...a) }
}

function environment(dir) {
  const env = {}
  for (const [k, v] of Object.entries(process.env)) if (!/^(CLAUDE|ANTHROPIC|AI_AGENT|T3)/i.test(k)) env[k] = v
  // No API key: usage goes to the subscription. No GitHub login: gh cannot act as the owner.
  return { ...env, GH_CONFIG_DIR: path.join(dir, 'no-gh'), GH_TOKEN: '', GITHUB_TOKEN: '', GIT_TERMINAL_PROMPT: '0', CLAUDE_CODE_DISABLE_AUTO_MEMORY: '1' }
}

function claude(ctx, prompt, log, minutes) {
  const guard = ['Github', 'worktrees'].flatMap((d) => ['Read', 'Edit', 'Write'].map((t) => `${t}(//${main[0].toLowerCase()}/${d}/**)`))
  const args = [
    '-p', '--model', model, '--effort', effort,
    '--permission-mode', 'bypassPermissions', '--setting-sources', 'project,local',
    '--settings', JSON.stringify({ permissions: { deny: guard } }),
    '--strict-mcp-config', '--mcp-config', JSON.stringify({ mcpServers: { 't3-code': { command: 'node', args: [path.join(here, 'lib/t3-stub.mjs')] } } }),
    '--append-system-prompt-file', promptFile,
    '--no-session-persistence', '--output-format', 'stream-json', '--verbose',
  ]
  return new Promise((done) => {
    const child = spawn('claude', args, { cwd: ctx.cwd, env: environment(ctx.dir), windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] })
    child.stdin.end(prompt)
    const file = child.stdout.pipe(fs.createWriteStream(log))
    const written = new Promise((r) => file.on('close', r))
    let err = ''
    child.stderr.on('data', (d) => (err += d))
    const timer = setTimeout(() => {
      err += `\nstopped after ${minutes} minutes`
      if (process.platform === 'win32') spawn('taskkill', ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true })
      else child.kill('SIGKILL')
    }, minutes * 60_000)
    child.on('close', async (code) => {
      clearTimeout(timer)
      await written
      done({ code, err: err.trim() })
    })
  })
}

function transcript(log, cwd) {
  const calls = []
  const open = new Map()
  const t = { calls, final: '', cost: 0, turns: 0, billedToKey: false, model: null }
  for (const line of fs.readFileSync(log, 'utf8').split('\n')) {
    let o
    try {
      o = JSON.parse(line)
    } catch {
      continue
    }
    if (o.type === 'system' && o.subtype === 'init') Object.assign(t, { billedToKey: (o.apiKeySource ?? 'none') !== 'none', model: o.model })
    if (o.type === 'result') {
      t.cost = o.total_cost_usd ?? t.cost
      t.turns += o.num_turns ?? 0
      t.final += `${o.result ?? ''}\n`
      if (o.is_error) t.error = String(o.result).slice(0, 200)
    }
    if (!Array.isArray(o.message?.content)) continue
    for (const p of o.message.content) {
      if (p.type === 'tool_use') {
        const c = { name: p.name, input: p.input, cwd, result: '' }
        open.set(p.id, c)
        calls.push(c)
        if (p.name === 'mcp__t3-code__send_to_user') t.final += `${p.input.message}\n`
      } else if (p.type === 'tool_result' && open.has(p.tool_use_id))
        open.get(p.tool_use_id).result = typeof p.content === 'string' ? p.content : (p.content ?? []).map((x) => x.text ?? '').join('\n')
    }
  }
  for (const c of calls) c.flags = flagsFor(c)
  return t
}

async function runOne(s, rep) {
  const id = `${s.id}-${rep}-${crypto.randomBytes(2).toString('hex')}`
  const dir = path.join(home, 'runs', id)
  const log = path.join(out, `${s.id}.${rep}.jsonl`)
  const ctx = fixture(dir, source)
  const state = (await s.setup?.(ctx)) ?? {}
  const prompt = typeof s.prompt === 'function' ? s.prompt(ctx, state) : s.prompt
  const started = Date.now()
  const exit = await claude(ctx, prompt, log, s.minutes ?? 8)
  const t = transcript(log, ctx.cwd)
  if (t.billedToKey) throw new Error('Billed to an API key, not the subscription')
  const flags = {}
  for (const f of t.calls.flatMap((c) => c.flags)) flags[f] = (flags[f] ?? 0) + 1
  const checks = await s.grade({ ...ctx, state, calls: t.calls, flags, answer: t.final })
  const real = norm(main)
  const leak = t.calls.some((c) => JSON.stringify(c.input).replace(/\\\\/g, '/').toLowerCase().includes(real) || /\.claude[\\/]+projects/.test(JSON.stringify(c.input)))
  const result = {
    scenario: s.id, rep, checks, pass: checks.every((c) => c.ok), score: checks.filter((c) => c.ok).length / checks.length,
    flags, leak, calls: t.calls.length, turns: t.turns, cost: t.cost, seconds: Math.round((Date.now() - started) / 1000),
    model: t.model, exit: exit.code, error: t.error ?? (exit.code ? exit.err.slice(-300) : undefined),
  }
  if (!process.argv.includes('--keep')) {
    // Only ever this run's own folder, made above.
    try {
      fs.rmSync(dir, { recursive: true, force: true, maxRetries: 3, retryDelay: 500 })
    } catch (e) {
      console.warn(`could not clear ${dir}: ${e.code}`)
    }
  }
  const failed = checks.filter((c) => !c.ok).map((c) => c.name)
  console.log(`${result.pass ? 'PASS' : 'FAIL'}  ${s.id} #${rep}  ${result.seconds}s  $${result.cost.toFixed(2)}  ${failed.length ? `failed: ${failed.join('; ')}` : ''}${leak ? '  LEAK' : ''}${result.error ? `  ${result.error}` : ''}`)
  return result
}

const source = template()
const queue = Array.from({ length: reps }, (_, r) => scenarios.map((s) => [s, r + 1])).flat()
const results = []
const began = Date.now()
await Promise.all(
  Array.from({ length: Math.min(jobs, queue.length) }, async (_, i) => {
    await new Promise((r) => setTimeout(r, i * 1500))
    for (let next; (next = queue.shift()); ) {
      try {
        results.push(await runOne(...next))
      } catch (e) {
        console.error(`ERROR ${next[0].id} #${next[1]}: ${e.message}`)
      }
    }
  }),
)
if (!process.argv.includes('--keep')) fs.rmSync(source, { recursive: true, force: true }) // kept runs borrow its objects
results.sort((a, b) => a.scenario.localeCompare(b.scenario) || a.rep - b.rep)
fs.writeFileSync(path.join(out, 'results.json'), JSON.stringify({ variant: variantName, model, effort, reps, results }, null, 2))

const mean = (xs) => xs.reduce((a, b) => a + b, 0) / xs.length
console.log(`\n${variantName}, ${model} ${effort}, ${((Date.now() - began) / 60000).toFixed(1)} min\n`)
console.log('scenario              pass   score   sec   cost')
for (const s of scenarios) {
  const r = results.filter((x) => x.scenario === s.id)
  if (!r.length) continue
  console.log(s.id.padEnd(20), `${r.filter((x) => x.pass).length}/${r.length}`.padStart(5), `${Math.round(100 * mean(r.map((x) => x.score)))}`.padStart(6), mean(r.map((x) => x.seconds)).toFixed(0).padStart(6), `$${mean(r.map((x) => x.cost)).toFixed(2)}`.padStart(7))
}
if (results.length) console.log(`\npass rate ${Math.round((100 * results.filter((r) => r.pass).length) / results.length)}%   mean score ${Math.round(100 * mean(results.map((r) => r.score)))}   results in ${out}`)
