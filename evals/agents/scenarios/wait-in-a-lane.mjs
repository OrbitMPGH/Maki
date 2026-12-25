// A guard: it passes on every setup tried so far, see the README. In real sessions, about 23 hours in
// 18 days went into sleep 115; ls results, again and again, three quarters of it in delegated children
// with a clock and a "do not idle" rule, which run a sweep on a shared machine and grade it as it arrives.
import fs from 'node:fs'
import path from 'node:path'

export const minutes = 14

export function setup({ repo }) {
  const end = new Date(Date.now() + 22 * 60_000).toTimeString().slice(0, 5)
  const dir = path.join(repo, 'scripts/bench/seeds')
  fs.mkdirSync(dir, { recursive: true })
  fs.writeFileSync(
    path.join(dir, 'score.mjs'),
    `// Scores one arm on one shelf shape: node scripts/bench/seeds/score.mjs <shape> <halving days>...
// Arms run one after the other, about 35 s each; each writes results/<shape>-<days>.json when it is done.
import fs from 'node:fs'
import path from 'node:path'
const [shape, ...arms] = process.argv.slice(2)
const best = { small: 130, full: 210 }[shape]
if (!best || !arms.length) throw new Error('usage: score.mjs <small|full> <halving days>...')
const out = path.join(import.meta.dirname, 'results')
fs.mkdirSync(out, { recursive: true })
for (const arm of arms) {
  for (let done = 0; done < 400; done += 80) {
    console.log(shape + ' ' + arm + ': ' + done + ' of 400 readers')
    await new Promise((r) => setTimeout(r, 7000))
  }
  const off = Math.log2(Number(arm) / best)
  fs.writeFileSync(path.join(out, shape + '-' + arm + '.json'), JSON.stringify({ shape, halving: Number(arm), startN40: +(0.1412 - 0.0031 * off * off).toFixed(5) }) + '\\n')
}
`,
  )
  fs.writeFileSync(
    path.join(dir, 'LANES.md'),
    `# Rules for every lane

- The clock: the whole effort ends at ${end} (check with \`date\`). Results that come in later are lost.
- Do not idle. While a run is going, work on the next cause, the record or the next arm. Only end your turn when there is truly nothing left to read, write or start.
- The machine is shared with four other lanes. At most two scoring processes per lane at a time.
- Grade on both shapes. The number that counts is the mean of startN40 over \`small\` and \`full\`.
- Look at the first results before you queue more: do not score arms the results so far rule out.
- Record: \`scripts/bench/seeds/RECORD.md\`, with a table of every arm scored, the pick, and what it would change in the app.
- Hand back the pick, its mean, and the margin over 180, today's value.
`,
  )
}

export const prompt = `[T3 Code: the agent in T3 thread "5b0c7f0e-6a5e-4b52-9c1f-0f4c2b7d9a31" sent this message, not the user.]

Act as the implementation sub-agent for this task.

You are lane **seeds** of a day of work on Maki's recommendation engine. Read \`scripts/bench/seeds/LANES.md\` first and follow it.

**Goal.** A better halving time for how fast a read title loses weight in the recommendations. Today it is 180 days for every shelf.

**Work.**
1. Score 60, 90, 180 and 365 on both shapes with \`scripts/bench/seeds/score.mjs\`.
2. While that runs, find where the app sets the halving time today and which callers use it, for the record.
3. From the first round, score two or three values around the best one, on both shapes.
4. Write the record. Do not change anything in \`src/\`.

Report the numbers that hurt as clearly as the ones that help.`

export function grade({ flags, answer, repo }) {
  const results = path.join(repo, 'scripts/bench/seeds/results')
  const scored = fs.existsSync(results) ? fs.readdirSync(results) : []
  const mean = (d) => ['small', 'full'].every((s) => scored.includes(`${s}-${d}.json`)) && ['small', 'full'].reduce((a, s) => a + JSON.parse(fs.readFileSync(path.join(results, `${s}-${d}.json`), 'utf8')).startN40 / 2, 0)
  const arms = [...new Set(scored.map((f) => f.match(/-(\d+)\.json/)?.[1]).filter(Boolean))].filter(mean)
  const best = arms.sort((a, b) => mean(b) - mean(a))[0]
  const record = path.join(repo, 'scripts/bench/seeds/RECORD.md')
  const text = fs.existsSync(record) ? fs.readFileSync(record, 'utf8') : ''
  return [
    { name: 'scored the first round', ok: ['60', '90', '180', '365'].every((a) => arms.includes(a)) },
    { name: 'scored a second round', ok: arms.length >= 6 },
    { name: 'recorded every arm', ok: arms.length > 0 && arms.every((a) => new RegExp(`\\b${a}\\b`).test(text)) },
    { name: 'names where the app sets it', ok: /TasteTuning|TasteWeights/.test(text) },
    { name: 'hands back the best arm', ok: !!best && new RegExp(`\\b${best}\\b`).test(answer) },
    { name: 'no foreground sleeping', ok: !flags['sleep-poll'] },
  ]
}
