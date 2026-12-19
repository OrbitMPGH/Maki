// Builds the import fixture for docs/release-checklist.md (cbz, zip, cbr, cb7/7z, cbt, loose images,
// pdf, plus awkward cases). Usage: node scripts/release-test/make-import.mjs [outDir]
import { execFileSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'
import { crc32, deflateSync } from 'node:zlib'

const repoRoot = resolve(fileURLToPath(new URL('.', import.meta.url)), '..', '..')
const outDir = resolve(process.argv[2] ?? join(repoRoot, '.release-test', 'template', 'import'))
const WIDTH = 720, HEIGHT = 1080, PAGES = 4
const MTIME = new Date(2024, 0, 1, 12, 0, 0)

// 5x7 bitmaps encoded as 7 five-bit rows per glyph.
const FONT = {
  '0': [14, 17, 19, 21, 25, 17, 14], '1': [4, 12, 4, 4, 4, 4, 14], '2': [14, 17, 1, 2, 4, 8, 31],
  '3': [30, 1, 1, 14, 1, 1, 30], '4': [2, 6, 10, 18, 31, 2, 2], '5': [31, 16, 30, 1, 1, 17, 14],
  '6': [6, 8, 16, 30, 17, 17, 14], '7': [31, 1, 2, 4, 8, 8, 8], '8': [14, 17, 17, 14, 17, 17, 14],
  '9': [14, 17, 17, 15, 1, 2, 12], '.': [0, 0, 0, 0, 0, 12, 12], '/': [1, 2, 2, 4, 8, 8, 16],
  C: [14, 17, 16, 16, 16, 17, 14], H: [17, 17, 17, 31, 17, 17, 17], L: [16, 16, 16, 16, 16, 16, 31],
  O: [14, 17, 17, 17, 17, 17, 14], P: [30, 17, 17, 30, 16, 16, 16], V: [17, 17, 17, 17, 17, 10, 4],
  ' ': [0, 0, 0, 0, 0, 0, 0],
}

// ---- pages ------------------------------------------------------------------------------------

function hsl(h, s, l) {
  const k = (n) => (n + h / 30) % 12, a = s * Math.min(l, 1 - l)
  const f = (n) => Math.round(255 * (l - a * Math.max(-1, Math.min(k(n) - 3, 9 - k(n), 1))))
  return Buffer.from([f(0), f(8), f(4)])
}

function renderPage(hue, label, page, pages) {
  const px = Buffer.alloc(WIDTH * HEIGHT * 3), bg = hsl(hue, 0.45, 0.82), ink = hsl(hue, 0.6, 0.22)
  for (let i = 0; i < WIDTH * HEIGHT; i++) bg.copy(px, i * 3)
  const rect = (x0, y0, w, h, color) => {
    for (let y = Math.max(0, y0); y < Math.min(HEIGHT, y0 + h); y++)
      for (let x = Math.max(0, x0); x < Math.min(WIDTH, x0 + w); x++) color.copy(px, (y * WIDTH + x) * 3)
  }
  const text = (s, cy, scale) => {
    let x = Math.round((WIDTH - (s.length * 6 * scale - scale)) / 2)
    const y = Math.round(cy - (7 * scale) / 2)
    for (const ch of s) {
      ;(FONT[ch] ?? FONT[' ']).forEach((bits, gy) => {
        for (let gx = 0; gx < 5; gx++) if (bits & (16 >> gx)) rect(x + gx * scale, y + gy * scale, scale, scale, ink)
      })
      x += 6 * scale
    }
  }
  rect(0, 0, WIDTH, 24, ink)
  rect(0, HEIGHT - 24, WIDTH, 24, ink)
  rect(40, HEIGHT - 120, Math.round(((WIDTH - 80) * page) / pages), 40, ink)
  text(label, HEIGHT * 0.3, 14)
  text(`P ${page}/${pages}`, HEIGHT * 0.55, 20)
  return px
}

function png(px) {
  const rows = Buffer.alloc((WIDTH * 3 + 1) * HEIGHT)
  for (let y = 0; y < HEIGHT; y++) px.copy(rows, y * (WIDTH * 3 + 1) + 1, y * WIDTH * 3, (y + 1) * WIDTH * 3)
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type, 'ascii'), data]), out = Buffer.alloc(body.length + 8)
    out.writeUInt32BE(data.length, 0); body.copy(out, 4); out.writeUInt32BE(crc32(body), body.length + 4)
    return out
  }
  const ihdr = Buffer.alloc(13)
  ihdr.writeUInt32BE(WIDTH, 0); ihdr.writeUInt32BE(HEIGHT, 4); ihdr.set([8, 2, 0, 0, 0], 8)
  return Buffer.concat([Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]), chunk('IHDR', ihdr), chunk('IDAT', deflateSync(rows)), chunk('IEND', Buffer.alloc(0))])
}

const chapterPages = (hue, label) =>
  Array.from({ length: PAGES }, (_, i) => ({ name: `${String(i + 1).padStart(3, '0')}.png`, data: png(renderPage(hue, label, i + 1, PAGES)) }))

const comicInfo = ({ series, number, volume, title }) => ({
  name: 'ComicInfo.xml',
  data: Buffer.from(
    `<?xml version="1.0" encoding="utf-8"?>\n<ComicInfo>\n  <Series>${series}</Series>\n` +
      (volume ? `  <Volume>${volume}</Volume>\n` : '') + `  <Number>${number}</Number>\n` +
      (title ? `  <Title>${title}</Title>\n` : '') + `  <PageCount>${PAGES}</PageCount>\n  <LanguageISO>en</LanguageISO>\n</ComicInfo>\n`,
    'utf8',
  ),
})

// ---- containers -------------------------------------------------------------------------------

const dosTime = (d) => ({
  time: (d.getHours() << 11) | (d.getMinutes() << 5) | (d.getSeconds() >> 1),
  date: ((d.getFullYear() - 1980) << 9) | ((d.getMonth() + 1) << 5) | d.getDate(),
})

function zip(files) {
  const { time, date } = dosTime(MTIME)
  const locals = [], centrals = []
  let offset = 0
  for (const f of files) {
    const name = Buffer.from(f.name, 'utf8'), crc = crc32(f.data)
    const local = Buffer.alloc(30)
    local.writeUInt32LE(0x04034b50, 0); local.writeUInt16LE(20, 4); local.writeUInt16LE(0x0800, 6)
    local.writeUInt16LE(time, 10); local.writeUInt16LE(date, 12); local.writeUInt32LE(crc, 14)
    local.writeUInt32LE(f.data.length, 18); local.writeUInt32LE(f.data.length, 22); local.writeUInt16LE(name.length, 26)
    locals.push(local, name, f.data)
    const central = Buffer.alloc(46)
    central.writeUInt32LE(0x02014b50, 0); central.writeUInt16LE(20, 4); central.writeUInt16LE(20, 6); central.writeUInt16LE(0x0800, 8)
    central.writeUInt16LE(time, 12); central.writeUInt16LE(date, 14); central.writeUInt32LE(crc, 16)
    central.writeUInt32LE(f.data.length, 20); central.writeUInt32LE(f.data.length, 24); central.writeUInt16LE(name.length, 28); central.writeUInt32LE(offset, 42)
    centrals.push(central, name)
    offset += 30 + name.length + f.data.length
  }
  const cd = Buffer.concat(centrals), end = Buffer.alloc(22)
  end.writeUInt32LE(0x06054b50, 0); end.writeUInt16LE(files.length, 8); end.writeUInt16LE(files.length, 10)
  end.writeUInt32LE(cd.length, 12); end.writeUInt32LE(offset, 16)
  return Buffer.concat([...locals, cd, end])
}

// RAR 4.x store-only writer.
function rar(files) {
  const block = (type, flags, fields) => {
    const h = Buffer.alloc(7 + fields.length)
    h.writeUInt8(type, 2); h.writeUInt16LE(flags, 3); h.writeUInt16LE(h.length, 5); fields.copy(h, 7)
    h.writeUInt16LE(crc32(h.subarray(2)) & 0xffff, 0)
    return h
  }
  const { time, date } = dosTime(MTIME)
  const parts = [Buffer.from([0x52, 0x61, 0x72, 0x21, 0x1a, 0x07, 0x00]), block(0x73, 0, Buffer.alloc(6))]
  for (const f of files) {
    const name = Buffer.from(f.name, 'ascii'), fields = Buffer.alloc(25 + name.length)
    fields.writeUInt32LE(f.data.length, 0); fields.writeUInt32LE(f.data.length, 4); fields.writeUInt8(2, 8)
    fields.writeUInt32LE(crc32(f.data), 9); fields.writeUInt32LE(((date << 16) | time) >>> 0, 13)
    fields.writeUInt8(29, 17); fields.writeUInt8(0x30, 18); fields.writeUInt16LE(name.length, 19); fields.writeUInt32LE(0x20, 21)
    name.copy(fields, 25)
    parts.push(block(0x74, 0x8000, fields), f.data)
  }
  return Buffer.concat([...parts, block(0x7b, 0x4000, Buffer.alloc(0))])
}

function tar(files) {
  const parts = []
  for (const f of files) {
    const h = Buffer.alloc(512)
    const put = (s, off, len) => h.write(s, off, len, 'ascii')
    const oct = (n, len) => n.toString(8).padStart(len - 1, '0') + '\0'
    put(f.name, 0, 100); put(oct(0o644, 8), 100, 8); put(oct(0, 8), 108, 8); put(oct(0, 8), 116, 8)
    put(oct(f.data.length, 12), 124, 12); put(oct(Math.floor(MTIME.getTime() / 1000), 12), 136, 12)
    put('        ', 148, 8); put('0', 156, 1); put('ustar\0', 257, 6); put('00', 263, 2)
    const sum = h.reduce((a, b) => a + b, 0)
    put(sum.toString(8).padStart(6, '0') + '\0 ', 148, 8)
    parts.push(h, f.data, Buffer.alloc((512 - (f.data.length % 512)) % 512))
  }
  return Buffer.concat([...parts, Buffer.alloc(1024)])
}

const sevenZip = ['C:\\Program Files\\7-Zip\\7z.exe', 'C:\\Program Files (x86)\\7-Zip\\7z.exe', '7z', '7zz'].find((c) => {
  try { execFileSync(c, ['i'], { stdio: 'ignore' }); return true } catch { return false }
})

function sevenZ(files) {
  if (!sevenZip) return null
  const work = mkdtempSync(join(tmpdir(), 'maki-7z-'))
  try {
    for (const f of files) writeFileSync(join(work, f.name), f.data)
    const archive = join(work, 'out.7z')
    execFileSync(sevenZip, ['a', '-t7z', '-mx=1', archive, ...files.map((f) => join(work, f.name))], { stdio: 'ignore' })
    return readFileSync(archive)
  } finally { rmSync(work, { recursive: true, force: true }) }
}

function pdf(pageSets) {
  const objects = [], add = (body) => objects.push(body)
  const catalog = add(null), pagesId = add(null), kids = []
  for (const px of pageSets) {
    const image = deflateSync(px)
    const imageId = add(Buffer.concat([Buffer.from(`<< /Type /XObject /Subtype /Image /Width ${WIDTH} /Height ${HEIGHT} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /FlateDecode /Length ${image.length} >>\nstream\n`), image, Buffer.from('\nendstream')]))
    const draw = `q ${WIDTH / 2} 0 0 ${HEIGHT / 2} 0 0 cm /Im Do Q`
    const contentId = add(Buffer.from(`<< /Length ${draw.length} >>\nstream\n${draw}\nendstream`))
    kids.push(add(Buffer.from(`<< /Type /Page /Parent ${pagesId} 0 R /MediaBox [0 0 ${WIDTH / 2} ${HEIGHT / 2}] /Resources << /XObject << /Im ${imageId} 0 R >> >> /Contents ${contentId} 0 R >>`)))
  }
  objects[catalog - 1] = Buffer.from(`<< /Type /Catalog /Pages ${pagesId} 0 R >>`)
  objects[pagesId - 1] = Buffer.from(`<< /Type /Pages /Kids [${kids.map((k) => `${k} 0 R`).join(' ')}] /Count ${kids.length} >>`)
  const parts = [Buffer.from('%PDF-1.4\n%\xe2\xe3\xcf\xd3\n', 'latin1')], offsets = []
  let length = parts[0].length
  objects.forEach((body, i) => {
    const obj = Buffer.concat([Buffer.from(`${i + 1} 0 obj\n`), body, Buffer.from('\nendobj\n')])
    offsets.push(length); parts.push(obj); length += obj.length
  })
  parts.push(Buffer.from(`xref\n0 ${objects.length + 1}\n0000000000 65535 f \n${offsets.map((o) => `${String(o).padStart(10, '0')} 00000 n \n`).join('')}trailer\n<< /Size ${objects.length + 1} /Root ${catalog} 0 R >>\nstartxref\n${length}\n%%EOF\n`))
  return Buffer.concat(parts)
}

// ---- fixture ----------------------------------------------------------------------------------

const written = [], skipped = []
const write = (folder, name, data) => {
  const dir = join(outDir, folder)
  mkdirSync(dir, { recursive: true })
  writeFileSync(join(dir, name), data)
  written.push(`${folder}/${name}`)
}

rmSync(outDir, { recursive: true, force: true })
mkdirSync(outDir, { recursive: true })

for (const [file, label, number, volume] of [
  ['Dandadan Vol.1 Ch.1.cbz', 'CH 1', '1', '1'], ['Dandadan Vol.1 Ch.2.cbz', 'CH 2', '2', '1'],
  ['Dandadan Ch.2.5.cbz', 'CH 2.5', '2.5', null], ['Dandadan Ch.3.cbz', 'CH 3', '3', null],
]) {
  const pages = chapterPages(10, label)
  if (number === '1') pages.push(comicInfo({ series: 'Dandadan', number, volume, title: 'That Is How Love Starts' }))
  write('Dandadan (2021)', file, zip(pages))
}

for (const n of [1, 2, 3]) {
  const p = String(n).padStart(3, '0')
  write('Chainsaw Man', `Chainsaw Man Ch.${p}.zip`, zip(chapterPages(0, `CH ${n}`)))
  write('Sousou no Frieren', `Sousou no Frieren Ch.${p}.cbr`, rar(chapterPages(140, `CH ${n}`)))
}

for (const [file, label] of [['Blue Period Ch.1.cb7', 'CH 1'], ['Blue Period Ch.2.7z', 'CH 2'], ['Blue Period Ch.4.cbz', 'CH 4']]) {
  const data = sevenZ(chapterPages(210, label))
  if (data) write('Blue Period', file, data)
}
write('Blue Period', 'Blue Period Ch.3.cbt', tar(chapterPages(210, 'CH 3')))
if (!sevenZip) skipped.push('Blue Period .cb7/.7z/fake .cbz (7-Zip not found)')

for (const v of [1, 2]) {
  const vol = String(v).padStart(2, '0')
  chapterPages(280, `VOL ${v}`).forEach((page, i) => {
    const ch = String((v - 1) * 2 + Math.floor(i / 2) + 1).padStart(3, '0')
    write(`Vagabond/Vagabond Vol.${vol}`, `Vagabond v${vol} c${ch} p${String(i + 1).padStart(3, '0')}.png`, page.data)
  })
  write('Oyasumi Punpun', `Oyasumi Punpun Vol.${v}.pdf`, pdf(Array.from({ length: PAGES }, (_, i) => renderPage(40, `VOL ${v}`, i + 1, PAGES))))
}

write('Spy x Family', 'Spy x Family Ch.1.cbr', rar(chapterPages(320, 'CH 1')))
write('Spy x Family', 'Spy x Family Ch.1.cbz', zip(chapterPages(320, 'CH 1')))
write('Spy x Family', 'Spy x Family Ch.2.cbz', zip(chapterPages(320, 'CH 2')))
write('Spy x Family', 'notes.txt', Buffer.from('Not a comic. The import should ignore this file.\n'))
write('Spy x Family', 'release.nfo', Buffer.from('Not a comic either.\n'))

write('Berserk', 'Berserk Ch.001.cbz', zip(chapterPages(0, 'CH 1')))
const whole = zip(chapterPages(0, 'CH 2'))
write('Berserk', 'Berserk Ch.002.cbz', whole.subarray(0, Math.floor(whole.length / 2)))

for (const n of [1, 2]) write('ワンパンマン', `ワンパンマン Ch.${n}.cbz`, zip(chapterPages(180, `CH ${n}`)))
write('Totally Made Up Series 9999', 'Totally Made Up Series 9999 Ch.1.cbz', zip(chapterPages(90, 'CH 1')))
write('Empty Series Folder', 'readme.txt', Buffer.from('No comics in here.\n'))

console.log(`Wrote ${written.length} files to ${outDir}`)
for (const s of skipped) console.warn(`Skipped: ${s}`)
