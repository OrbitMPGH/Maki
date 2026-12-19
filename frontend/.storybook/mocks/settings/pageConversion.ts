import { http, HttpResponse, type HttpHandler } from 'msw'
import type {
  EstimateBucket, PageConversionEstimate, PageConversionPlanRequest, PageConversionRule,
  PageConversionRules, PageConversionSample, PageConversionSamples, PageConversionScope,
  PageConversionScopeRequest, PageConversionSettings, PageConversionStatus, PageConversionStop,
  PageSplitPreview, RowSamplesRequest,
} from '../../../src/api/pageConversion'
import { api, getRoutes } from '../api'
import { seriesById } from '../shared'
import { pageConversionIdle } from './data'

const sample = (
  fileId: number, seriesId: number, seriesTitle: string, chapterLabel: string,
  page: number, pageCount: number, reason: PageConversionSample['reason'], tier: string, fileSize: number,
) => ({ fileId, chapterId: fileId, seriesId, seriesTitle, chapterLabel, page, pageCount, reason, tier, fileSize }) satisfies PageConversionSample

export const sampleGreyscale = sample(1090, 1, 'Lanterns Over Kasumi', 'Vol.1 Ch.9', 14, 38, 'greyscale', 'volume', 52_428_800)
export const sampleColour = sample(6120, 6, 'Ashen Crown Regression', 'Ch.12', 21, 62, 'colour', 'aggregator', 9_437_184)
export const sampleHeaviest = sample(3050, 3, 'Iron Petal Academy', 'Ch.5', 9, 24, 'heaviest', 'scanlator', 31_457_280)
export const sampleColourSecond = sample(6240, 6, 'Ashen Crown Regression', 'Ch.24', 30, 58, 'colour', 'aggregator', 10_485_760)
export const pageConversionSamples = { samples: [sampleGreyscale, sampleColour, sampleHeaviest] } satisfies PageConversionSamples

export const ruleLeaveScraped = { id: 1, name: 'Leave scraped chapters alone', conditions: { tiers: ['aggregator'] }, action: 'skip', stop: null } satisfies PageConversionRule
export const ruleSqueezeVolumes = { id: 2, name: 'Squeeze volumes harder', conditions: { tiers: ['volume'], sizeOverBytes: 100 * 1024 * 1024 }, action: 'convert', stop: 'balanced' } satisfies PageConversionRule
export const pageConversionRules = { rules: [ruleLeaveScraped, ruleSqueezeVolumes] } satisfies PageConversionRules

const GB = 1024 ** 3
const MB = 1024 ** 2
const gb = (n: number) => Math.round(n * GB)
const ruleBuckets = [{ files: 1240, bytes: gb(3.6) }, { files: 365, bytes: gb(73.8) }]

export const pageConversionScope = {
  rules: ruleBuckets, default: { files: 94, bytes: gb(1.9) }, overrides: { files: 18, bytes: gb(2.1) },
  alreadyCompact: { files: 41, bytes: gb(0.9) }, convertedEarlier: { files: 412, bytes: gb(31.4) },
} satisfies PageConversionScope

const scopeFor = (request: PageConversionScopeRequest): PageConversionScope => ({
  ...pageConversionScope, rules: request.rules.map((_, i) => ruleBuckets[i] ?? { files: 12, bytes: 400 * MB }),
})

const noBucket = { skip: false, files: 0, bytes: 0, sampledFiles: 0, expected: 0, expectedLow: 0, expectedHigh: 0, hardlinkedBytes: 0, seconds: 0, secondsLow: 0, secondsHigh: 0 } satisfies EstimateBucket
export const estimateSkipBucket = { ...noBucket, skip: true, files: 1527, bytes: gb(18.1), expected: gb(18.1), expectedLow: gb(18.1), expectedHigh: gb(18.1) } satisfies EstimateBucket
export const estimateConvertBucket = { ...noBucket, files: 365, bytes: gb(73.8), sampledFiles: 12, expected: gb(50.4), expectedLow: gb(48.6), expectedHigh: gb(52.2), hardlinkedBytes: gb(32.9), seconds: 48 * 60, secondsLow: 41 * 60, secondsHigh: 55 * 60 } satisfies EstimateBucket
export const estimateDefaultBucket = { ...noBucket, files: 94, bytes: gb(1.9), sampledFiles: 12, expected: gb(1.3), expectedLow: gb(1.24), expectedHigh: gb(1.36), seconds: 6 * 60, secondsLow: 5 * 60, secondsHigh: 7 * 60 } satisfies EstimateBucket

export const estimateResult = {
  rules: [estimateSkipBucket, estimateConvertBucket], default: estimateDefaultBucket,
  overrides: { ...noBucket, files: 18, bytes: gb(2.1), sampledFiles: 6, expected: gb(1.2), expectedLow: gb(1.12), expectedHigh: gb(1.28), seconds: 150, secondsLow: 120, secondsHigh: 180 },
  passedOver: {
    hardlinkedFiles: 143, hardlinkedBytes: gb(32.9), cleanupDue: 22, alreadyCompact: 41, downloadInFlight: 3, pendingImport: 9,
    skippedByRule: 1527, skippedByRuleBytes: gb(18.1), neverSeries: 2, neverFiles: 56, neverBytes: gb(4.2),
    undone: 7, alreadyChecked: 212, alreadyCheckedBytes: gb(5.6),
  },
  convertedEarlier: [
    { checkedWith: 'webp:high', files: 1204, savedBytes: gb(9.8) },
    { checkedWith: 'avif:balanced+png', files: 80, savedBytes: gb(2.4) },
    { checkedWith: 'unknown', files: 12, savedBytes: gb(0.3) },
  ],
  convertedWithOriginalInTrash: 37, msPerMegapixel: 410,
  total: { files: 477, bytes: gb(77.8), sampled: true, expected: gb(52.9), expectedLow: gb(51.1), expectedHigh: gb(54.7), seconds: 56 * 60 + 30, secondsLow: 49 * 60, secondsHigh: 64 * 60 },
} satisfies NonNullable<PageConversionEstimate['result']>

const stamp = '2026-10-19T11:50:00Z'
export const estimateIdle = { state: 'idle', done: 0, total: 0, result: null, error: null, startedAtUtc: null, finishedAtUtc: null, planHash: null } satisfies PageConversionEstimate
export const estimateDone = { state: 'done', done: 36, total: 36, result: estimateResult, error: null, startedAtUtc: stamp, finishedAtUtc: '2026-10-19T11:52:10Z', planHash: 'plan-a' } satisfies PageConversionEstimate
export const estimateRunning = { ...estimateIdle, state: 'running', done: 14, total: 36, startedAtUtc: stamp, planHash: 'plan-a' } satisfies PageConversionEstimate
export const estimateFailed = { ...estimateIdle, state: 'failed', done: 9, total: 36, error: 'The library could not be read while sampling.', startedAtUtc: stamp, finishedAtUtc: '2026-10-19T11:50:40Z', planHash: 'plan-a' } satisfies PageConversionEstimate
export const startedEstimate = { ...estimateRunning, done: 0 } satisfies PageConversionEstimate

const estimateFor = (request: PageConversionPlanRequest): PageConversionEstimate => ({
  ...estimateDone,
  result: { ...estimateResult, rules: request.rules.map((rule) => (rule.action === 'skip' ? estimateSkipBucket : estimateConvertBucket)) },
})

export const ORIGINAL_BYTES = 1_240_000
const SHARE: Record<'webp' | 'avif' | 'jxl', Record<PageConversionStop, number>> = {
  jxl: { smallest: 0.38, compact: 0.45, balanced: 0.53, high: 0.71, lossless: 1 },
  webp: { smallest: 0.37, compact: 0.45, balanced: 0.54, high: 0.8, lossless: 1 },
  avif: { smallest: 0.27, compact: 0.38, balanced: 0.43, high: 0.62, lossless: 1 },
}
const BLUR: Record<PageConversionStop, number> = { smallest: 1.4, compact: 0.9, balanced: 0.5, high: 0.15, lossless: 0 }

function colourSvg(blur: number, hue: number): string {
  const filter = blur > 0 ? `<filter id="soft"><feGaussianBlur stdDeviation="${blur}"/></filter>` : ''
  const apply = blur > 0 ? ' filter="url(#soft)"' : ''
  const lines = Array.from({ length: 18 }, (_, i) => `<line x1="490" y1="${700 + i * 14}" x2="${820 - (i % 4) * 40}" y2="${700 + i * 14}"/>`).join('')
  return `<svg xmlns="http://www.w3.org/2000/svg" width="900" height="1300" viewBox="0 0 900 1300"><defs><linearGradient id="sky" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="hsl(${hue} 60% 22%)"/><stop offset="1" stop-color="hsl(${(hue + 40) % 360} 70% 68%)"/></linearGradient>${filter}</defs><rect width="900" height="1300" fill="#fbfaf6"/><g${apply}><rect x="60" y="60" width="780" height="560" fill="url(#sky)" stroke="#1d1b22" stroke-width="3"/><circle cx="640" cy="230" r="90" fill="hsl(${(hue + 180) % 360} 80% 70%)"/><path d="M60 620 L320 380 L520 560 L700 420 L840 620 Z" fill="hsl(${(hue + 120) % 360} 35% 30%)"/><rect x="60" y="660" width="380" height="580" fill="hsl(${(hue + 20) % 360} 55% 58%)" stroke="#1d1b22" stroke-width="3"/><circle cx="250" cy="900" r="110" fill="#f2d2b6" stroke="#1d1b22" stroke-width="2"/><rect x="470" y="660" width="370" height="580" fill="hsl(${(hue + 210) % 360} 40% 82%)" stroke="#1d1b22" stroke-width="3"/><g stroke="#1d1b22" stroke-width="1">${lines}</g></g></svg>`
}

function pageSvg(blur: number, hue: number): string {
  const filter = blur > 0 ? `<filter id="soft"><feGaussianBlur stdDeviation="${blur}"/></filter>` : ''
  const apply = blur > 0 ? ' filter="url(#soft)"' : ''
  const ink = `hsl(${hue} 20% 14%)`
  const lines = Array.from({ length: 22 }, (_, i) => `<line x1="490" y1="${650 + i * 12}" x2="${820 - (i % 5) * 30}" y2="${650 + i * 12}"/>`).join('')
  return `<svg xmlns="http://www.w3.org/2000/svg" width="900" height="1300" viewBox="0 0 900 1300"><defs><pattern id="tone" width="6" height="6" patternUnits="userSpaceOnUse"><circle cx="3" cy="3" r="1.3" fill="${ink}"/></pattern><pattern id="fine" width="3" height="3" patternUnits="userSpaceOnUse"><circle cx="1.5" cy="1.5" r="0.6" fill="${ink}"/></pattern>${filter}</defs><rect width="900" height="1300" fill="#fbfaf6"/><g${apply}><rect x="60" y="60" width="780" height="520" fill="none" stroke="${ink}" stroke-width="3"/><rect x="60" y="60" width="780" height="520" fill="url(#tone)" opacity="0.55"/><circle cx="300" cy="320" r="150" fill="#fbfaf6" stroke="${ink}" stroke-width="2"/><circle cx="300" cy="320" r="150" fill="url(#fine)"/><path d="M520 120 L760 520 M540 120 L780 520 M560 120 L800 520 M580 120 L820 520" stroke="${ink}" stroke-width="1"/><rect x="60" y="620" width="380" height="620" fill="url(#tone)" opacity="0.8" stroke="${ink}" stroke-width="3"/><rect x="470" y="620" width="370" height="290" fill="none" stroke="${ink}" stroke-width="3"/><rect x="470" y="950" width="370" height="290" fill="url(#fine)" stroke="${ink}" stroke-width="3"/><g stroke="${ink}" stroke-width="1">${lines}</g></g></svg>`
}

const fileHue = (fileId: number) => (fileId * 47) % 360
const isColourFile = (fileId: number) => fileId === sampleColour.fileId || fileId === sampleColourSecond.fileId || fileId === TALL_FILE_ID
const pageFor = (fileId: number, blur: number) => (isColourFile(fileId) ? colourSvg(blur, fileHue(fileId)) : pageSvg(blur, fileHue(fileId)))

const sizeHeaders = (encoded: number, keptReason?: string, colour = false) => ({
  'Content-Type': 'image/svg+xml', 'X-Maki-Original-Bytes': String(ORIGINAL_BYTES),
  'X-Maki-Encoded-Bytes': String(encoded), 'X-Maki-Colour': colour ? '1' : '0',
  ...(keptReason ? { 'X-Maki-Kept': '1', 'X-Maki-Kept-Reason': keptReason } : {}),
})

export const keptPreviewHandler = (reason: string) =>
  http.get(api('/pageconversion/preview/:fileId/:page'), ({ params, request }) => {
    const original = new URL(request.url).searchParams.get('original') === 'true'
    return new HttpResponse(pageSvg(0, fileHue(Number(params.fileId))), { headers: sizeHeaders(ORIGINAL_BYTES, original ? undefined : reason) })
  })

export const TALL_FILE_ID = 7300
const TALL_WIDTH = 720
const TALL_HEIGHT = 15200
const TALL_GUTTERS = [1700, 3900, 6300, 8800, 11200, 13600].map((top) => [top, top + 140])

function stripSvg(): string {
  const panels: string[] = []
  let top = 0
  TALL_GUTTERS.forEach(([start, end], i) => {
    panels.push(`<rect x="0" y="${top}" width="${TALL_WIDTH}" height="${start - top}" fill="hsl(${(i * 53) % 360} 45% 62%)"/>`)
    top = end
  })
  panels.push(`<rect x="0" y="${top}" width="${TALL_WIDTH}" height="${TALL_HEIGHT - top}" fill="hsl(300 45% 62%)"/>`)
  return `<svg xmlns="http://www.w3.org/2000/svg" width="${TALL_WIDTH}" height="${TALL_HEIGHT}" viewBox="0 0 ${TALL_WIDTH} ${TALL_HEIGHT}"><rect width="${TALL_WIDTH}" height="${TALL_HEIGHT}" fill="#ffffff"/>${panels.join('')}</svg>`
}

export function splitFor(height: number): PageSplitPreview {
  const cuts: number[] = []
  let start = 0
  while (TALL_HEIGHT - start > height) {
    const target = start + height
    const gutter = [...TALL_GUTTERS].reverse().find(([top]) => top <= target && top >= target - height * 0.4)
    const cut = gutter ? Math.min(Math.floor((gutter[0] + gutter[1]) / 2), target) : target
    if (TALL_HEIGHT - cut < height / 5) break
    cuts.push(cut)
    start = cut
  }
  return {
    sample: sample(TALL_FILE_ID, 7, 'Tower of the Long Night', 'Ch.41', 3, 9, 'tall', 'aggregator', 31_457_280),
    width: TALL_WIDTH, height: TALL_HEIGHT, cuts,
  }
}

export const splitHandlers: HttpHandler[] = [
  http.get(api('/pageconversion/split'), ({ request }) => HttpResponse.json(splitFor(Number(new URL(request.url).searchParams.get('height') ?? 5000)))),
  http.get(api(`/pageconversion/preview/${TALL_FILE_ID}/:page`), () => new HttpResponse(stripSvg(), { headers: sizeHeaders(ORIGINAL_BYTES) })),
]

export const pageConversionHandlers: HttpHandler[] = [
  ...splitHandlers,
  ...getRoutes({ '/pageconversion/rules': pageConversionRules, '/pageconversion/estimate': estimateIdle, '/pageconversion/samples': pageConversionSamples }),
  http.put(api('/pageconversion/plan'), async ({ request }) => {
    const { settings } = (await request.json()) as { settings: PageConversionSettings }
    return HttpResponse.json({ ...pageConversionIdle, settings } satisfies PageConversionStatus)
  }),
  http.put(api('/pageconversion/rules'), async ({ request }) => {
    const { rules } = (await request.json()) as PageConversionRules
    return HttpResponse.json({ rules: rules.map((rule, i) => ({ ...rule, id: rule.id ?? 100 + i })) } satisfies PageConversionRules)
  }),
  http.post(api('/pageconversion/scope'), async ({ request }) => HttpResponse.json(scopeFor((await request.json()) as PageConversionScopeRequest))),
  http.post(api('/pageconversion/estimate'), async ({ request }) => HttpResponse.json(estimateFor((await request.json()) as PageConversionPlanRequest))),
  http.post(api('/pageconversion/samples/row'), async ({ request }) => {
    const { kind } = (await request.json()) as RowSamplesRequest
    return HttpResponse.json({ samples: kind === 'colour' ? [sampleColour, sampleColourSecond] : [sampleGreyscale, sampleHeaviest] } satisfies PageConversionSamples)
  }),
  http.get(api('/pageconversion/samples/:fileId'), ({ params }) => {
    const fileId = Number(params.fileId)
    const series = seriesById(Math.floor(fileId / 1000))
    return HttpResponse.json(sample(fileId, series.id, series.title, `Ch.${(fileId % 1000) / 10}`, 11, 32, 'custom', 'scanlator', 20_971_520))
  }),
  http.get(api('/pageconversion/preview/:fileId/:page'), ({ params, request }) => {
    const fileId = Number(params.fileId)
    const query = new URL(request.url).searchParams
    const colour = isColourFile(fileId)
    if (query.get('original') === 'true') return new HttpResponse(pageFor(fileId, 0), { headers: sizeHeaders(ORIGINAL_BYTES, undefined, colour) })
    const stop = (query.get('stop') ?? 'high') as PageConversionStop
    const asked = query.get('format')
    const format = asked === 'avif' || asked === 'jxl' ? asked : 'webp'
    if (stop === 'lossless') return new HttpResponse(pageFor(fileId, 0), { headers: sizeHeaders(ORIGINAL_BYTES, 'lossless', colour) })
    return new HttpResponse(pageFor(fileId, BLUR[stop]), { headers: sizeHeaders(Math.round(ORIGINAL_BYTES * SHARE[format][stop]), undefined, colour) })
  }),
]
