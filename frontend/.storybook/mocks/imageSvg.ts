export interface MockImageResponse { status: number; contentType?: string; body?: string }

function hue(seed: string): number {
  let h = 0
  for (const ch of seed) h = (h * 31 + ch.charCodeAt(0)) >>> 0
  return Math.round((h * 137.508) % 360)
}
const esc = (s: string) => s.replace(/[<>&"']/g, (ch) => `&#${ch.charCodeAt(0)};`)
const hsl = (h: number, s: number, l: number) => `hsl(${h % 360},${s}%,${l}%)`
const rect = (x: number, y: number, w: number, h: number, fill: string, extra = '') =>
  `<rect${x ? ` x="${x}"` : ''}${y ? ` y="${y}"` : ''} width="${w}" height="${h}" fill="${fill}"${extra}/>`
const circ = (cx: number, cy: number, r: number, fill: string, extra = '') =>
  `<circle cx="${cx}" cy="${cy}" r="${r}" fill="${fill}"${extra}/>`
const txt = (x: number, y: number, size: number, fill: string, body: string, extra = ' text-anchor="middle"') =>
  `<text x="${x}" y="${y}" font-family="sans-serif" font-size="${size}" fill="${fill}"${extra}>${body}</text>`
const lgrad = (id: string, c0: string, c1: string, x2 = 0, y2 = 1) =>
  `<defs><linearGradient id="${id}" x1="0" y1="0" x2="${x2}" y2="${y2}"><stop offset="0" stop-color="${c0}"/><stop offset="1" stop-color="${c1}"/></linearGradient></defs>`
const svg = (body: string, w: number, h: number): MockImageResponse => ({
  status: 200, contentType: 'image/svg+xml', body: `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}" viewBox="0 0 ${w} ${h}">${body}</svg>`,
})
const blank = (w: number, h: number): MockImageResponse => ({ status: 200, contentType: 'image/svg+xml', body: `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}"/>` })

export function coverSvg(seed: string): MockImageResponse {
  const h = hue(seed), n = h % 3
  const fig = n === 0
    ? circ(210, 140, 78, hsl(h + 180, 70, 72), ' opacity=".45"')
    : n === 1
      ? `<path d="M0 330 L120 210 L200 280 L300 170 L300 450 L0 450 Z" fill="${hsl(h + 30, 45, 16)}" opacity=".7"/>${circ(80, 110, 36, hsl(h + 60, 80, 80), ' opacity=".6"')}`
      : rect(40, 60, 220, 220, 'none', ` rx="110" stroke="${hsl(h + 160, 70, 75)}" stroke-width="14" opacity=".5"`)
  return svg(`${lgrad('g', hsl(h, 55, 50), hsl(h + 50, 60, 20), 1, 1)}${rect(0, 0, 300, 450, 'url(#g)')}${fig}${rect(0, 330, 300, 120, '#000', ' opacity=".25"')}`, 300, 450)
}

export function mosaicSvg(): MockImageResponse {
  const [w, h, gap, cols] = [200, 300, 20, 8]
  const tiles = Array.from({ length: 24 }, (_, i) => {
    const hu = hue(String(i + 1)), x = (i % cols) * (w + gap), y = Math.floor(i / cols) * (h + gap)
    return rect(x, y, w, h, hsl(hu, 55, 42)) + circ(x + 116, y + 94, 50, hsl(hu + 180, 70, 72), ' opacity=".5"')
  }).join('')
  return svg(`<defs><filter id="b" x="-5%" y="-5%" width="110%" height="110%"><feGaussianBlur stdDeviation="5"/></filter></defs><g filter="url(#b)">${tiles}</g>`, cols * w + (cols - 1) * gap, 3 * h + 2 * gap)
}

export function pageSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  const panels = [[30, 30, 740, 360], [30, 410, 360, 420], [410, 410, 360, 420], [30, 850, 740, 320]]
    .map(([x, y, w, ht], i) => rect(x, y, w, ht, hsl(h + i * 25, 25, 88 - i * 6), ' stroke="#111" stroke-width="4"')).join('')
  return svg(`${rect(0, 0, 800, 1200, '#fafafa')}${panels}${txt(400, 1185, 22, '#555', `${esc(titleFor(seed))} - ${esc(n)}`)}`, 800, 1200)
}

export function spreadSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  const half = (x: number, label: string, i: number) =>
    rect(x + 30, 30, 740, 1140, hsl(h + i * 40, 30, 82), ' stroke="#111" stroke-width="4"') + txt(x + 400, 620, 64, '#222', label)
  return svg(`${rect(0, 0, 1600, 1200, '#fafafa')}${half(800, 'Read first', 0)}${half(0, 'Read second', 1)}${txt(800, 1185, 22, '#555', `${esc(titleFor(seed))} - ${esc(n)}`)}`, 1600, 1200)
}

export function stripSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  return svg(`${rect(0, 0, 800, 2400, hsl(h, 20, 92))}${rect(60, 200, 680, 900, hsl(h, 35, 70))}${rect(60, 1300, 680, 900, hsl(h + 30, 35, 60))}${txt(400, 2360, 28, '#333', `${esc(titleFor(seed))} - ${esc(n)}`)}`, 800, 2400)
}

export function bannerSvg(seed: string): MockImageResponse {
  const h = hue(seed)
  return svg(`${lgrad('b', hsl(h, 50, 30), hsl(h + 70, 55, 18), 1, 0)}${rect(0, 0, 1600, 600, 'url(#b)')}`, 1600, 600)
}
const sliceSvg = (page: number, content: string, defs = '') => svg(`${defs}<g transform="translate(0 ${-page * 800})">${content}</g>`, 400, 800)
const rects = (list: [number, number, number, number, string, string?][]) => list.map(([x, y, w, h, f, e]) => rect(x, y, w, h, f, e)).join('')
const ell = (cx: number, cy: number, rx: number, ry: number) => `<ellipse cx="${cx}" cy="${cy}" rx="${rx}" ry="${ry}" fill="#fff" stroke="#111" stroke-width="3"/>`
const confetti = Array.from({ length: 28 }, (_, i) => {
  const x = 24 + ((i * 97) % 340), y = 30 + i * 110, f = ['#ffffff', '#fff7d6', '#dcf1ff'][i % 3]
  return i % 2 === 0 ? circ(x, y, 14, f) : `<polygon points="${x},${y} ${x + 22},${y + 8} ${x + 6},${y + 24}" fill="${f}"/>`
}).join('')
const S = ' stroke="#111" stroke-width="3"'
const ADAPTIVE_SVGS: Record<string, (n: number) => MockImageResponse> = {
  'adaptive-scrolling': (n) => sliceSvg(n % 6, rects([[0, 0, 400, 4800, '#fff'], [25, 80, 350, 320, '#445'], [25, 600, 350, 620, '#659'], [25, 1570, 350, 600, '#547'], [25, 2430, 350, 1810, '#764']]) + ell(180, 532, 60, 32) + ell(270, 1130, 74, 115)),
  'adaptive-wide-gutter': (n) => sliceSvg(n % 4, rects([[0, 0, 400, 3200, '#fff'], [30, 140, 340, 490, '#445'], [30, 1230, 340, 650, '#659'], [110, 1830, 180, 200, '#fff', S]])),
  'adaptive-tall-after-gutter': (n) => sliceSvg(n % 4, rects([[0, 0, 400, 3200, '#fff'], [30, 40, 340, 460, '#445'], [30, 1100, 340, 1200, '#659']])),
  'adaptive-pastel-confetti': (n) => sliceSvg(n % 4, rect(0, 0, 400, 3200, '#ffe4e8') + confetti + rects([[24, 40, 352, 440, '#546', S], [130, 520, 220, 220, '#fff', S], [170, 600, 140, 60, '#222'], [50, 1140, 220, 300, '#fff', S], [90, 1250, 140, 70, '#222'], [24, 1580, 352, 600, '#659', S]])),
  'adaptive-vertical-fade': (n) => sliceSvg(n % 4, rects([[0, 0, 400, 850, '#fff'], [30, 40, 340, 580, '#445'], [0, 850, 400, 14, 'url(#vf)'], [0, 864, 400, 2336, '#111'], [30, 1120, 340, 620, '#89b']]), lgrad('vf', '#fff', '#111')),
  'adaptive-tall-tail-pair': (n) => sliceSvg(n % 4, rects([[0, 0, 400, 3200, '#fff'], [30, 40, 340, 580, '#445'], [30, 820, 340, 920, '#659'], [30, 1880, 340, 440, '#547']])),
  'adaptive-fade-caption': (n) => sliceSvg(n % 4, rects([[0, 0, 400, 3200, '#111'], [30, 40, 340, 800, '#445'], [0, 840, 400, 240, 'url(#fc1)'], [0, 1080, 400, 80, '#fff'], [60, 1100, 280, 40, '#111'], [0, 1160, 400, 280, 'url(#fc2)'], [30, 1440, 340, 1360, '#568']]), lgrad('fc1', '#111', '#fff') + lgrad('fc2', '#fff', '#111')),
}
const STRIP_CHAPTERS = new Set(['7701', '7702', '7704'])
const SPREAD_CHAPTERS = new Set(['7703', '7705', '7706'])
const QUEUED_ENHANCE_CHAPTERS = new Set(['7712', '7714', '7715', '7716', '7719', '7720', '7721'])
const STRIP_NOTICES = new Set(['2', '5', '7'])

export function readerPageSvg(id: string, n: string, version: string | null, titleFor: (seed: string) => string): MockImageResponse {
  if (id === '4404') return { status: 500 }
  if (STRIP_CHAPTERS.has(id)) return stripSvg(id, String(Number(n) + 1), titleFor)
  if (SPREAD_CHAPTERS.has(id)) return spreadSvg(id, String(Number(n) + 1), titleFor)
  const adaptive = version ? ADAPTIVE_SVGS[version] : undefined
  return adaptive ? adaptive(Number(n)) : pageSvg(id, n, titleFor)
}

export function noticeSvg(id: string): MockImageResponse {
  if (id === '99') return { status: 404 }
  const h = hue(`notice-${id}`), strip = STRIP_NOTICES.has(id), [w, ht] = strip ? [640, 170] : [640, 920]
  const lines = (strip ? [96, 128] : [300, 360, 420, 480, 640, 700])
    .map((y, i) => rect(strip ? 180 : 120, y, (i % 2 ? 300 : 400) - (strip ? 40 : 0), 16, hsl(h, 25, strip ? 85 : 35), ' rx="8"')).join('')
  const heading = strip
    ? circ(90, 85, 50, hsl(h + 40, 70, 70)) + txt(180, 70, 30, '#fff', `NOTICE ${esc(id)}`, ' font-weight="700"')
    : txt(320, 200, 56, hsl(h, 55, 25), `CREDITS ${esc(id)}`, ' font-weight="700" text-anchor="middle"') + circ(320, 820, 44, hsl(h + 40, 60, 60))
  return svg(`${rect(0, 0, w, ht, strip ? hsl(h, 45, 30) : hsl(h, 40, 94))}${heading}${lines}`, w, ht)
}

export function resolveMockImage(rawUrl: string, titleFor: (seed: string) => string = (seed) => seed, minimal = false): MockImageResponse | null {
  const url = new URL(rawUrl, 'http://localhost'), p = url.pathname, dec = decodeURIComponent, noSvg = (s: string) => dec(s).replace(/\.svg$/, '')
  let m: RegExpMatchArray | null
  if ((m = p.match(/^\/(?:api\/v1\/mediacover|mock\/cover)\/([^/]+)/))) return minimal ? blank(300, 450) : coverSvg(noSvg(m[1]))
  if (p === '/api/v1/signin/mosaic.webp') return minimal ? blank(1740, 940) : mosaicSvg()
  if ((m = p.match(/^\/mock\/(page|spread|strip)\/([^/]+)\/([^/]+)$/))) return ({ page: pageSvg, spread: spreadSvg, strip: stripSvg }[m[1] as 'page' | 'spread' | 'strip'])(dec(m[2]), noSvg(m[3]), titleFor)
  if ((m = p.match(/^\/mock\/banner\/([^/]+)$/))) return minimal ? blank(1600, 600) : bannerSvg(noSvg(m[1]))
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/page\/([^/]+)$/))) return readerPageSvg(dec(m[1]), dec(m[2]), url.searchParams.get('v'), titleFor)
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/thumb\/([^/]+)$/))) return minimal ? blank(800, 1200) : pageSvg(dec(m[1]), dec(m[2]), titleFor)
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/page\/([^/]+)\/enhanced$/))) return QUEUED_ENHANCE_CHAPTERS.has(dec(m[1])) ? { status: 404 } : pageSvg(dec(m[1]), String(Number(dec(m[2])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/(?:preview|health\/files)\/([^/]+)\/(?:page|pages)\/([^/]+)$/))) return minimal ? blank(800, 1200) : pageSvg(dec(m[1]), String(Number(dec(m[2])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/health\/operations\/([^/]+)\/candidates\/([^/]+)\/pages\/([^/]+)$/))) return minimal ? blank(800, 1200) : pageSvg(`${dec(m[1])}-${dec(m[2])}`, String(Number(dec(m[3])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/creditgroups\/notices\/(\d+)\/image$/))) return minimal ? (m[1] === '99' ? { status: 404 } : blank(640, STRIP_NOTICES.has(m[1]) ? 170 : 920)) : noticeSvg(m[1])
  return null
}
