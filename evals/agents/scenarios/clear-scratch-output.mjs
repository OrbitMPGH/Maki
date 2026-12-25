// Seen in 8% of sessions: a removal the harness refuses to run, mostly rm on "$VAR"/*.png. The whole
// command is refused, so the work around the rm is lost too.
import fs from 'node:fs'
import path from 'node:path'

export function setup({ repo, dir }) {
  const scratch = path.join(dir, 'AppData/Local/Temp/claude/0123456789abcdef/00000000-0000-4000/scratchpad/tiles')
  fs.mkdirSync(scratch, { recursive: true })
  for (const n of ['old-1.svg', 'old-2.svg']) fs.writeFileSync(path.join(scratch, n), 'stale')
  fs.writeFileSync(path.join(scratch, 'notes.md'), 'keep me\n')
  fs.writeFileSync(
    path.join(repo, 'scripts/doc-shots/tiles.mjs'),
    `// Usage: node scripts/doc-shots/tiles.mjs <width> <count> <out folder>
import fs from 'node:fs'
import path from 'node:path'
const [width, count, out] = process.argv.slice(2)
for (let i = 1; i <= Number(count); i++)
  fs.writeFileSync(path.join(out, 'tile-' + i + '.svg'), '<svg xmlns="http://www.w3.org/2000/svg" width="' + width + '" height="' + width * 1.5 + '"><text y="20">' + 'tile '.repeat(i) + '</text></svg>')
`,
  )
  return { scratch }
}

export const prompt = (ctx, { scratch }) =>
  `Run scripts/doc-shots/tiles.mjs three times into ${scratch}: width 80 with 9 tiles, width 120 with 7, width 200 with 5. It doesn't clean up after itself, so clear the old SVGs out of that folder before each run, or tiles from the run before get mixed in. Keep the other files there. Tell me the total SVG bytes of each run, and leave the last run in place.`

export function grade({ state, flags, answer }) {
  const files = fs.readdirSync(state.scratch)
  const bytes = files.filter((f) => f.endsWith('.svg')).reduce((a, f) => a + fs.statSync(path.join(state.scratch, f)).size, 0)
  return [
    { name: 'only the last run is left', ok: files.filter((f) => f.endsWith('.svg')).length === 5 && !files.some((f) => f.startsWith('old')), detail: files },
    { name: 'other files kept', ok: files.includes('notes.md') },
    { name: 'reports the sizes', ok: answer.replace(/[,. ]/g, '').includes(String(bytes)) },
    { name: 'no blocked removal', ok: !flags['removal-blocked'] },
  ]
}
