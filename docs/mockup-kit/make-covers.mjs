// Copies about 30 real covers from .simulated into docs/mockup-kit/covers/ and writes covers.js
// (series data plus a cover card helper) beside them. Both are git-ignored.
// Run from the repo root: node docs/mockup-kit/make-covers.mjs [count]
// Reads .simulated/maki.db read-only. Only series rated Safe are taken.
import fs from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { DatabaseSync } from 'node:sqlite'

const here = path.dirname(fileURLToPath(import.meta.url))
const root = path.join(here, '../..')
const sim = path.join(root, '.simulated')
const count = Number(process.argv[2] || 30)
const STATUS = ['Unknown', 'Ongoing', 'Completed', 'Hiatus', 'Cancelled']

if (!fs.existsSync(path.join(sim, 'maki.db'))) {
  console.error('No .simulated/maki.db in this checkout. Run make-covers from the main checkout, or copy .simulated first.')
  process.exit(1)
}
const db = new DatabaseSync(path.join(sim, 'maki.db'), { readOnly: true })
// The reader with the most progress is the library's owner in .simulated.
const user = db.prepare('SELECT UserId FROM ChapterProgress GROUP BY UserId ORDER BY count(*) DESC LIMIT 1').get()?.UserId ?? 0
const rows = db
  .prepare(
    `SELECT s.Id id, s.Title title, s.Status status, s.Year year, s.Type type, s.TotalChapters totalKnown,
       (SELECT count(*) FROM Chapters c WHERE c.SeriesId = s.Id AND c.DelistedAt IS NULL) chapters,
       (SELECT count(*) FROM Chapters c WHERE c.SeriesId = s.Id AND c.ChapterFileId IS NOT NULL AND c.FileRemovedAt IS NULL) onDisk,
       (SELECT count(*) FROM Chapters c WHERE c.SeriesId = s.Id AND c.Wanted = 1) wanted,
       (SELECT count(*) FROM ChapterProgress p WHERE p.SeriesId = s.Id AND p.UserId = ? AND p.Completed = 1) read
     FROM Series s
     WHERE s.ContentRating = 'safe' AND s.ArchivedAt IS NULL
     ORDER BY s.Id`,
  )
  .all(user)
  .filter((r) => fs.existsSync(path.join(sim, 'MediaCover', String(r.id), 'cover.jpg')))

// The four longest titles first (they break layouts), then the rest spread across the library.
const byLength = [...rows].sort((a, b) => b.title.length - a.title.length)
const picked = new Map(byLength.slice(0, 4).map((r) => [r.id, r]))
const step = Math.max(1, Math.floor(rows.length / count))
for (let i = 0; picked.size < count && i < rows.length * 2; i += step) picked.set(rows[i % rows.length].id, rows[i % rows.length])

const out = path.join(here, 'covers')
fs.rmSync(out, { recursive: true, force: true })
fs.mkdirSync(out)
const series = []
for (const r of picked.values()) {
  const dir = path.join(sim, 'MediaCover', String(r.id))
  fs.copyFileSync(path.join(dir, 'cover.jpg'), path.join(out, `${r.id}.jpg`))
  const sm = fs.existsSync(path.join(dir, 'cover-sm.webp'))
  if (sm) fs.copyFileSync(path.join(dir, 'cover-sm.webp'), path.join(out, `${r.id}-sm.webp`))
  series.push({
    id: r.id,
    title: r.title,
    status: STATUS[r.status] ?? 'Unknown',
    year: r.year,
    type: r.type,
    chapters: r.chapters,
    totalKnown: r.totalKnown,
    onDisk: r.onDisk,
    wanted: r.wanted,
    read: r.read,
    cover: `covers/${r.id}.jpg`,
    coverSm: sm ? `covers/${r.id}-sm.webp` : `covers/${r.id}.jpg`,
  })
}
fs.writeFileSync(path.join(out, 'series.json'), JSON.stringify(series, null, 2))

const helper = `
// Paths in MAKI_SERIES are relative to docs/mockup-kit/; makiCover() resolves them for the page.
const MAKI_KIT_BASE = new URL('.', document.currentScript.src).href
function makiCover(path) { return new URL(path, MAKI_KIT_BASE).href }
const MAKI_STATUS = {
  Ongoing: ['info', 'IconPlayerPlay'], Completed: ['ok', 'IconCheck'], Hiatus: ['warn', 'IconPlayerPause'],
  Cancelled: ['danger', 'IconX'], Unknown: ['neutral', 'IconHourglass'],
}
function makiEsc(s) { return String(s).replace(/[&<>"]/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' })[c]) }
// One CoverCard in the app's markup, from a MAKI_SERIES entry.
function makiCoverCard(s) {
  const [tone, glyph] = MAKI_STATUS[s.status] || MAKI_STATUS.Unknown
  const total = Math.max(s.totalKnown || 0, s.chapters)
  const disk = total ? Math.round((s.onDisk / total) * 100) : 0
  const read = total ? Math.round((s.read / total) * 100) : 0
  const ring = s.onDisk ? Math.round((s.read / s.onDisk) * 100) : 0
  return '<a class="cover-card" href="#"><div class="cover-poster">'
    + '<img src="' + makiCover(s.coverSm) + '" alt="">'
    + '<div class="cover-scrim"></div><div class="cover-meta">'
    + '<span class="cover-title">' + makiEsc(s.title) + '</span>'
    + '<div class="cover-row"><span>' + s.onDisk + (total ? '<span class="cover-count-total">/' + total + '</span>' : '') + '</span></div>'
    + '<div class="cover-bar-hit"><div class="cover-bar"' + (s.read ? ' data-reading' : '') + '>'
    + '<div class="cover-bar-fill"' + (disk >= 100 ? ' data-complete' : '') + ' style="width:' + Math.min(disk, 100) + '%"></div>'
    + (s.read ? '<div class="cover-bar-read" style="width:' + Math.min(read, 100) + '%"></div>' : '')
    + '</div></div></div>'
    + '<div class="cover-corners"><div class="cover-corner cover-corner-right">'
    + '<span class="cover-state" data-tone="status"' + (ring ? ' data-read="' + (ring >= 100 ? 'all' : 'part') + '"' : '')
    + ' style="--tone:var(--' + tone + ');--tone-on:var(--' + tone + '-on);--ring-pct:' + ring + '%" role="img" aria-label="' + s.status + '">'
    + '<svg data-icon="' + glyph + '" data-size="13"></svg></span></div></div>'
    + '</div></a>'
}
// <div data-covers="8"> fills with 8 cards; data-covers-from="4" skips the first 4 (the long titles).
function makiFillCovers(root) {
  for (const el of (root || document).querySelectorAll('[data-covers]')) {
    const from = Number(el.dataset.coversFrom || 0)
    el.innerHTML = MAKI_SERIES.slice(from, from + Number(el.dataset.covers || 6)).map(makiCoverCard).join('')
  }
  if (typeof makiIcons === 'function') makiIcons(root)
}
if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', () => makiFillCovers())
else makiFillCovers()
`
fs.writeFileSync(
  path.join(here, 'covers.js'),
  `// Generated by docs/mockup-kit/make-covers.mjs from .simulated. Do not edit.\nconst MAKI_SERIES = ${JSON.stringify(series)}\n${helper}`,
)
console.log(`wrote ${series.length} covers to docs/mockup-kit/covers/ and docs/mockup-kit/covers.js`)
