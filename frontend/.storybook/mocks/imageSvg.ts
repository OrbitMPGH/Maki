// Pure SVG generators and route matcher for mocked images, with zero external imports so
// Storybook's Vite middleware (main.ts) can load it directly in Node without pulling in msw.

export interface MockImageResponse {
  status: number
  contentType?: string
  body?: string
}

// Deterministic per seed, so a series keeps its colour everywhere it appears.
// Golden-angle steps spread consecutive ids (1, 2, 3...) across the wheel instead of clustering.
function hue(seed: string): number {
  let h = 0
  for (const c of seed) h = (h * 31 + c.charCodeAt(0)) >>> 0
  return Math.round((h * 137.508) % 360)
}

function escapeXml(s: string): string {
  return s.replace(/[<>&"']/g, (c) => `&#${c.charCodeAt(0)};`)
}

function svg(body: string, w: number, h: number): MockImageResponse {
  return {
    status: 200,
    contentType: 'image/svg+xml',
    body: `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}" viewBox="0 0 ${w} ${h}">${body}</svg>`,
  }
}

export function coverSvg(seed: string): MockImageResponse {
  const h = hue(seed)
  const n = h % 3
  const figure =
    n === 0
      ? `<circle cx="210" cy="140" r="78" fill="hsl(${(h + 180) % 360},70%,72%)" opacity=".45"/>`
      : n === 1
        ? `<path d="M0 330 L120 210 L200 280 L300 170 L300 450 L0 450 Z" fill="hsl(${(h + 30) % 360},45%,16%)" opacity=".7"/><circle cx="80" cy="110" r="36" fill="hsl(${(h + 60) % 360},80%,80%)" opacity=".6"/>`
        : `<rect x="40" y="60" width="220" height="220" rx="110" fill="none" stroke="hsl(${(h + 160) % 360},70%,75%)" stroke-width="14" opacity=".5"/>`
  return svg(
    `<defs><linearGradient id="g" x1="0" y1="0" x2="1" y2="1"><stop offset="0" stop-color="hsl(${h},55%,50%)"/><stop offset="1" stop-color="hsl(${(h + 50) % 360},60%,20%)"/></linearGradient></defs>` +
      `<rect width="300" height="450" fill="url(#g)"/>${figure}<rect y="330" width="300" height="120" fill="#000" opacity=".25"/>`,
    300,
    450,
  )
}

export function mosaicSvg(): MockImageResponse {
  const [w, h, gap, cols] = [200, 300, 20, 8]
  const tiles = Array.from({ length: 24 }, (_, i) => {
    const hu = hue(String(i + 1))
    const [x, y] = [(i % cols) * (w + gap), Math.floor(i / cols) * (h + gap)]
    return `<rect x="${x}" y="${y}" width="${w}" height="${h}" fill="hsl(${hu},55%,42%)"/><circle cx="${x + 116}" cy="${y + 94}" r="50" fill="hsl(${(hu + 180) % 360},70%,72%)" opacity=".5"/>`
  }).join('')
  return svg(
    `<defs><filter id="b" x="-5%" y="-5%" width="110%" height="110%"><feGaussianBlur stdDeviation="5"/></filter></defs><g filter="url(#b)">${tiles}</g>`,
    cols * w + (cols - 1) * gap,
    3 * h + 2 * gap,
  )
}

export function pageSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  const panels = [
    [30, 30, 740, 360],
    [30, 410, 360, 420],
    [410, 410, 360, 420],
    [30, 850, 740, 320],
  ]
    .map(([x, y, w, ht], i) => `<rect x="${x}" y="${y}" width="${w}" height="${ht}" fill="hsl(${(h + i * 25) % 360},25%,${88 - i * 6}%)" stroke="#111" stroke-width="4"/>`)
    .join('')
  return svg(
    `<rect width="800" height="1200" fill="#fafafa"/>${panels}<text x="400" y="1185" font-family="sans-serif" font-size="22" text-anchor="middle" fill="#555">${escapeXml(titleFor(seed))} - ${escapeXml(n)}</text>`,
    800,
    1200,
  )
}

export function spreadSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  const half = (x: number, label: string, i: number) =>
    `<rect x="${x + 30}" y="30" width="740" height="1140" fill="hsl(${(h + i * 40) % 360},30%,82%)" stroke="#111" stroke-width="4"/>` +
    `<text x="${x + 400}" y="620" font-family="sans-serif" font-size="64" text-anchor="middle" fill="#222">${label}</text>`
  return svg(
    `<rect width="1600" height="1200" fill="#fafafa"/>${half(800, 'Read first', 0)}${half(0, 'Read second', 1)}<text x="800" y="1185" font-family="sans-serif" font-size="22" text-anchor="middle" fill="#555">${escapeXml(titleFor(seed))} - ${escapeXml(n)}</text>`,
    1600,
    1200,
  )
}

export function stripSvg(seed: string, n: string, titleFor: (seed: string) => string): MockImageResponse {
  const h = hue(seed)
  return svg(
    `<rect width="800" height="2400" fill="hsl(${h},20%,92%)"/><rect x="60" y="200" width="680" height="900" fill="hsl(${h},35%,70%)"/><rect x="60" y="1300" width="680" height="900" fill="hsl(${(h + 30) % 360},35%,60%)"/><text x="400" y="2360" font-family="sans-serif" font-size="28" text-anchor="middle" fill="#333">${escapeXml(titleFor(seed))} - ${escapeXml(n)}</text>`,
    800,
    2400,
  )
}

function framingSvg(page: number): MockImageResponse {
  return svg(
    `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="4800" fill="#fff"/>' +
      '<rect x="25" y="80" width="350" height="320" fill="#445"/>' +
      '<ellipse cx="180" cy="532" rx="60" ry="32" fill="#fff" stroke="#111" stroke-width="3"/>' +
      '<rect x="25" y="600" width="350" height="620" fill="#659"/>' +
      '<ellipse cx="270" cy="1130" rx="74" ry="115" fill="#fff" stroke="#111" stroke-width="3"/>' +
      '<rect x="25" y="1570" width="350" height="600" fill="#547"/>' +
      '<rect x="25" y="2430" width="350" height="1810" fill="#764"/></g>',
    400,
    800,
  )
}

function wideGutterSvg(page: number): MockImageResponse {
  return svg(
    `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="3200" fill="#fff"/>' +
      '<rect x="30" y="140" width="340" height="490" fill="#445"/>' +
      '<rect x="30" y="1230" width="340" height="650" fill="#659"/>' +
      '<rect x="110" y="1830" width="180" height="200" fill="#fff" stroke="#111" stroke-width="3"/></g>',
    400,
    800,
  )
}

function tallAfterGutterSvg(page: number): MockImageResponse {
  return svg(
    `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="3200" fill="#fff"/>' +
      '<rect x="30" y="40" width="340" height="460" fill="#445"/>' +
      '<rect x="30" y="1100" width="340" height="1200" fill="#659"/></g>',
    400,
    800,
  )
}

function pastelConfettiSvg(page: number): MockImageResponse {
  const shapes = Array.from({ length: 28 }, (_, i) => {
    const x = 24 + ((i * 97) % 340)
    const y = 30 + i * 110
    const color = i % 3 === 0 ? '#ffffff' : i % 3 === 1 ? '#fff7d6' : '#dcf1ff'
    return i % 2 === 0
      ? `<circle cx="${x}" cy="${y}" r="14" fill="${color}"/>`
      : `<polygon points="${x},${y} ${x + 22},${y + 8} ${x + 6},${y + 24}" fill="${color}"/>`
  }).join('')
  return svg(
    `<g transform="translate(0 ${-page * 800})">` +
      `<rect width="400" height="3200" fill="#ffe4e8"/>${shapes}` +
      '<rect x="24" y="40" width="352" height="440" fill="#546" stroke="#111" stroke-width="3"/>' +
      '<rect x="130" y="520" width="220" height="220" fill="#fff" stroke="#111" stroke-width="3"/>' +
      '<rect x="170" y="600" width="140" height="60" fill="#222"/>' +
      '<rect x="50" y="1140" width="220" height="300" fill="#fff" stroke="#111" stroke-width="3"/>' +
      '<rect x="90" y="1250" width="140" height="70" fill="#222"/>' +
      '<rect x="24" y="1580" width="352" height="600" fill="#659" stroke="#111" stroke-width="3"/></g>',
    400,
    800,
  )
}

function verticalFadeSvg(page: number): MockImageResponse {
  return svg(
    '<defs><linearGradient id="vf" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#111"/></linearGradient></defs>' +
      `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="850" fill="#fff"/>' +
      '<rect x="30" y="40" width="340" height="580" fill="#445"/>' +
      '<rect y="850" width="400" height="14" fill="url(#vf)"/>' +
      '<rect y="864" width="400" height="2336" fill="#111"/>' +
      '<rect x="30" y="1120" width="340" height="620" fill="#89b"/></g>',
    400,
    800,
  )
}

function tallTailPairSvg(page: number): MockImageResponse {
  return svg(
    `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="3200" fill="#fff"/>' +
      '<rect x="30" y="40" width="340" height="580" fill="#445"/>' +
      '<rect x="30" y="820" width="340" height="920" fill="#659"/>' +
      '<rect x="30" y="1880" width="340" height="440" fill="#547"/></g>',
    400,
    800,
  )
}

function fadeCaptionBeforeTallSvg(page: number): MockImageResponse {
  return svg(
    '<defs>' +
      '<linearGradient id="fc1" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#111"/><stop offset="1" stop-color="#fff"/></linearGradient>' +
      '<linearGradient id="fc2" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#fff"/><stop offset="1" stop-color="#111"/></linearGradient>' +
    '</defs>' +
      `<g transform="translate(0 ${-page * 800})">` +
      '<rect width="400" height="3200" fill="#111"/>' +
      '<rect x="30" y="40" width="340" height="800" fill="#445"/>' +
      '<rect y="840" width="400" height="240" fill="url(#fc1)"/>' +
      '<rect y="1080" width="400" height="80" fill="#fff"/>' +
      '<rect x="60" y="1100" width="280" height="40" fill="#111"/>' +
      '<rect y="1160" width="400" height="280" fill="url(#fc2)"/>' +
      '<rect x="30" y="1440" width="340" height="1360" fill="#568"/></g>',
    400,
    800,
  )
}

export function bannerSvg(seed: string): MockImageResponse {
  const h = hue(seed)
  return svg(
    `<defs><linearGradient id="b" x1="0" y1="0" x2="1" y2="0"><stop offset="0" stop-color="hsl(${h},50%,30%)"/><stop offset="1" stop-color="hsl(${(h + 70) % 360},55%,18%)"/></linearGradient></defs><rect width="1600" height="600" fill="url(#b)"/>`,
    1600,
    600,
  )
}

const STRIP_CHAPTERS = new Set(['7701', '7702', '7704'])
const SPREAD_CHAPTERS = new Set(['7703', '7705', '7706'])
const QUEUED_ENHANCE_CHAPTERS = new Set(['7712', '7714', '7715', '7716', '7719', '7720', '7721'])

export function readerPageSvg(
  id: string,
  n: string,
  version: string | null,
  titleFor: (seed: string) => string,
): MockImageResponse {
  if (id === '4404') return { status: 500 }
  if (STRIP_CHAPTERS.has(id)) return stripSvg(id, String(Number(n) + 1), titleFor)
  if (SPREAD_CHAPTERS.has(id)) return spreadSvg(id, String(Number(n) + 1), titleFor)
  if (version === 'adaptive-scrolling') return framingSvg(Number(n) % 6)
  if (version === 'adaptive-wide-gutter') return wideGutterSvg(Number(n) % 4)
  if (version === 'adaptive-tall-after-gutter') return tallAfterGutterSvg(Number(n) % 4)
  if (version === 'adaptive-pastel-confetti') return pastelConfettiSvg(Number(n) % 4)
  if (version === 'adaptive-vertical-fade') return verticalFadeSvg(Number(n) % 4)
  if (version === 'adaptive-tall-tail-pair') return tallTailPairSvg(Number(n) % 4)
  if (version === 'adaptive-fade-caption') return fadeCaptionBeforeTallSvg(Number(n) % 4)
  return pageSvg(id, n, titleFor)
}

const STRIP_NOTICES = new Set(['2', '5', '7'])

export function noticeSvg(id: string): MockImageResponse {
  if (id === '99') return { status: 404 }
  const h = hue(`notice-${id}`)
  const strip = STRIP_NOTICES.has(id)
  const [w, ht] = strip ? [640, 170] : [640, 920]
  const lines = (strip ? [96, 128] : [300, 360, 420, 480, 640, 700])
    .map((y, i) => `<rect x="${strip ? 180 : 120}" y="${y}" width="${(i % 2 ? 300 : 400) - (strip ? 40 : 0)}" height="16" rx="8" fill="hsl(${h},25%,${strip ? 85 : 35}%)"/>`)
    .join('')
  const heading = strip
    ? `<circle cx="90" cy="85" r="50" fill="hsl(${(h + 40) % 360},70%,70%)"/><text x="180" y="70" font-family="sans-serif" font-size="30" font-weight="700" fill="#fff">NOTICE ${escapeXml(id)}</text>`
    : `<text x="320" y="200" font-family="sans-serif" font-size="56" font-weight="700" text-anchor="middle" fill="hsl(${h},55%,25%)">CREDITS ${escapeXml(id)}</text><circle cx="320" cy="820" r="44" fill="hsl(${(h + 40) % 360},60%,60%)"/>`
  return svg(
    `<rect width="${w}" height="${ht}" fill="${strip ? `hsl(${h},45%,30%)` : `hsl(${h},40%,94%)`}"/>${heading}${lines}`,
    w,
    ht,
  )
}

function blankSvg(w: number, h: number): MockImageResponse {
  return {
    status: 200,
    contentType: 'image/svg+xml',
    body: `<svg xmlns="http://www.w3.org/2000/svg" width="${w}" height="${h}"/>`,
  }
}

export function resolveMockImage(
  rawUrl: string,
  titleFor: (seed: string) => string = (seed) => seed,
  minimal = false,
): MockImageResponse | null {
  const url = new URL(rawUrl, 'http://localhost')
  const p = url.pathname
  let m: RegExpMatchArray | null
  if ((m = p.match(/^\/api\/v1\/mediacover\/([^/]+)\/[^/]+$/)))
    return minimal ? blankSvg(300, 450) : coverSvg(decodeURIComponent(m[1]))
  if ((m = p.match(/^\/mock\/cover\/([^/]+)$/)))
    return minimal ? blankSvg(300, 450) : coverSvg(decodeURIComponent(m[1]).replace(/\.svg$/, ''))
  if (p === '/api/v1/signin/mosaic.webp') return minimal ? blankSvg(1740, 940) : mosaicSvg()
  if ((m = p.match(/^\/mock\/page\/([^/]+)\/([^/]+)$/)))
    return pageSvg(decodeURIComponent(m[1]), decodeURIComponent(m[2]).replace(/\.svg$/, ''), titleFor)
  if ((m = p.match(/^\/mock\/spread\/([^/]+)\/([^/]+)$/)))
    return spreadSvg(decodeURIComponent(m[1]), decodeURIComponent(m[2]).replace(/\.svg$/, ''), titleFor)
  if ((m = p.match(/^\/mock\/strip\/([^/]+)\/([^/]+)$/)))
    return stripSvg(decodeURIComponent(m[1]), decodeURIComponent(m[2]).replace(/\.svg$/, ''), titleFor)
  if ((m = p.match(/^\/mock\/banner\/([^/]+)$/)))
    return minimal ? blankSvg(1600, 600) : bannerSvg(decodeURIComponent(m[1]).replace(/\.svg$/, ''))
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/page\/([^/]+)$/)))
    return readerPageSvg(decodeURIComponent(m[1]), decodeURIComponent(m[2]), url.searchParams.get('v'), titleFor)
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/thumb\/([^/]+)$/)))
    return minimal ? blankSvg(800, 1200) : pageSvg(decodeURIComponent(m[1]), decodeURIComponent(m[2]), titleFor)
  if ((m = p.match(/^\/api\/v1\/reader\/chapter\/([^/]+)\/page\/([^/]+)\/enhanced$/))) {
    const id = decodeURIComponent(m[1])
    if (QUEUED_ENHANCE_CHAPTERS.has(id)) return { status: 404 }
    return pageSvg(id, String(Number(decodeURIComponent(m[2])) + 1), titleFor)
  }
  if ((m = p.match(/^\/api\/v1\/preview\/([^/]+)\/page\/([^/]+)$/)))
    return minimal ? blankSvg(800, 1200) : pageSvg(decodeURIComponent(m[1]), String(Number(decodeURIComponent(m[2])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/health\/files\/([^/]+)\/pages\/([^/]+)$/)))
    return minimal ? blankSvg(800, 1200) : pageSvg(decodeURIComponent(m[1]), String(Number(decodeURIComponent(m[2])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/health\/operations\/([^/]+)\/candidates\/([^/]+)\/pages\/([^/]+)$/)))
    return minimal ? blankSvg(800, 1200) : pageSvg(`${decodeURIComponent(m[1])}-${decodeURIComponent(m[2])}`, String(Number(decodeURIComponent(m[3])) + 1), titleFor)
  if ((m = p.match(/^\/api\/v1\/creditgroups\/notices\/(\d+)\/image$/))) {
    if (minimal) {
      if (m[1] === '99') return { status: 404 }
      return STRIP_NOTICES.has(m[1]) ? blankSvg(640, 170) : blankSvg(640, 920)
    }
    return noticeSvg(m[1])
  }
  return null
}
