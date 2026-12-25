#!/usr/bin/env node
// How often each failure happens in the real transcripts under ~/.claude/projects.
//   node evals/agents/lib/history.mjs [--since 2026-12-07] [--examples repo-sweep]
import fs from 'node:fs'
import os from 'node:os'
import path from 'node:path'
import readline from 'node:readline'
import { Worker, isMainThread, parentPort, workerData } from 'node:worker_threads'
import { detectors, flagsFor, sleptSeconds } from './detectors.mjs'

const root = path.join(os.homedir(), '.claude/projects')

async function scan(files, since) {
  const out = []
  const sessions = []
  for (const f of files) {
    const open = new Map()
    let session = null
    const lines = readline.createInterface({ input: fs.createReadStream(f, { highWaterMark: 1 << 20 }) })
    for await (const line of lines) {
      if (!line.includes('"tool_use"') && !line.includes('"tool_result"')) continue
      let o
      try {
        o = JSON.parse(line)
      } catch {
        continue
      }
      if (!o.timestamp || o.timestamp < since || !Array.isArray(o.message?.content)) continue
      if (!/maki/i.test(o.cwd ?? '') || /maki-evals/i.test(o.cwd)) continue
      session ??= o.sessionId
      for (const p of o.message.content) {
        if (p.type === 'tool_use') open.set(p.id, { id: p.id, name: p.name, input: p.input, cwd: o.cwd, t: o.timestamp })
        else if (p.type === 'tool_result' && open.has(p.tool_use_id)) {
          const c = open.get(p.tool_use_id)
          open.delete(p.tool_use_id)
          c.result = typeof p.content === 'string' ? p.content : (p.content ?? []).map((x) => x.text ?? '').join('\n')
          const secs = (new Date(o.timestamp) - new Date(c.t)) / 1000
          for (const flag of flagsFor(c))
            out.push({ id: c.id, flag, session: o.sessionId, secs, slept: flag === 'sleep-poll' ? sleptSeconds(c.input.command) : 0, cmd: String(c.input?.command ?? '').slice(0, 300), t: c.t })
        }
      }
    }
    if (session) sessions.push(session)
  }
  return { out, sessions }
}

if (!isMainThread) {
  parentPort.postMessage(await scan(workerData.files, workerData.since))
} else {
  const arg = (n, d) => (process.argv.includes(n) ? process.argv[process.argv.indexOf(n) + 1] : d)
  const since = arg('--since', '2026-12-07')
  const files = []
  const walk = (d) => {
    for (const e of fs.readdirSync(d, { withFileTypes: true })) {
      const p = path.join(d, e.name)
      if (e.isSymbolicLink()) continue
      if (e.isDirectory()) walk(p)
      else if (e.name.endsWith('.jsonl')) {
        const s = fs.statSync(p)
        if (s.mtimeMs >= Date.parse(since)) files.push([p, s.size])
      }
    }
  }
  walk(root)
  files.sort((a, b) => b[1] - a[1])
  const shards = Array.from({ length: 5 }, () => ({ size: 0, files: [] }))
  for (const [p, size] of files) {
    const s = shards.reduce((a, b) => (b.size < a.size ? b : a))
    s.size += size
    s.files.push(p)
  }
  const parts = await Promise.all(
    shards.map((s) => new Promise((ok, bad) => new Worker(new URL(import.meta.url), { workerData: { files: s.files, since } }).once('message', ok).once('error', bad))),
  )
  // Resumed and forked sessions repeat earlier calls.
  const seen = new Set()
  const hits = parts.flatMap((p) => p.out).filter((h) => !seen.has(h.id + h.flag) && seen.add(h.id + h.flag))
  const total = new Set(parts.flatMap((p) => p.sessions)).size
  console.log(`since ${since}: ${total} Maki sessions with tool calls\n`)
  console.log('failure                   calls  sessions  share   minutes')
  for (const k of Object.keys(detectors)) {
    const h = hits.filter((x) => x.flag === k)
    const s = new Set(h.map((x) => x.session)).size
    const mins = h.reduce((a, x) => a + (k === 'sleep-poll' ? Math.min(x.slept, x.secs) : x.secs), 0) / 60
    console.log(k.padEnd(24), String(h.length).padStart(6), String(s).padStart(9), `${Math.round((100 * s) / total)}%`.padStart(6), mins.toFixed(0).padStart(9))
  }
  const ex = arg('--examples')
  if (ex) for (const h of hits.filter((x) => x.flag === ex).slice(-Number(arg('--n', 12)))) console.log(`\n${h.t.slice(0, 16)} ${h.session.slice(0, 8)} ${h.secs.toFixed(0)}s\n${h.cmd}`)
}
