import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse, type HttpHandler } from 'msw'
import { api, emptyApi, getJson } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import { route, type Scope } from '../../../.storybook/storyHelpers'
import type { ReaderManifest, ServerPageState } from '../../api/reader'
import ReaderPage from './ReaderPage'
import type { ReaderPrefs } from './prefs'

const open = (id: number) => route('/read/:chapterId', [`/read/${id}`])

const meta = {
  title: 'Pages/Reader/ReaderPage/Enhance',
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...open(1132) },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms))
const page6 = (c: Scope) => c.findByRole('img', { name: 'Chapter 132 - page 6' })
const serverImg = (el: HTMLElement) => el.querySelector<HTMLImageElement>('img.reader-enhanced-server')
const enhancedCanvas = (el: HTMLElement) => el.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')

const withManifest = (over: Partial<ReaderManifest>, prefs: Partial<ReaderPrefs> = {}) =>
  getJson('/reader/chapter/:id', { ...chapters[1132], ...over, prefs: { ...chapters[1132].prefs, ...prefs } })
const serverMethod = (chapterId: number, enhanceServer = chapters[1132].enhanceServer, prefs: Partial<ReaderPrefs> = {}, over: Partial<ReaderManifest> = {}) =>
  withManifest({ chapterId, enhanceServer, ...over }, { enhance: 'always', enhanceMethod: 'server:span-s', ...prefs })

const postEnhance = <T,>(id: number, fn: (body: T) => unknown) =>
  http.post(api(`/reader/chapter/${id}/enhance`), async ({ request }) => HttpResponse.json(fn((await request.json()) as T)))
const enhanceAnswer = (id: number, state: ServerPageState, asked: number[][] = []) =>
  postEnhance<{ pages: number[] }>(id, ({ pages }) => { asked.push(pages); return { pages: pages.map((page) => ({ page, state })) } })
const noEnhanced = (id: number) => emptyApi('get', `/reader/chapter/${id}/page/:n/enhanced`, 404)

const enhanceStory = (id: number, msw: HttpHandler[], play: Story['play'], extra?: Partial<Story>): Story => ({
  parameters: { ...open(id), msw }, play, ...extra,
})
const queuedStory = (id: number, play: Story['play'], prefs: Partial<ReaderPrefs> = {}, asked?: number[][], extra?: Partial<Story>) =>
  enhanceStory(id, [serverMethod(id, undefined, prefs), enhanceAnswer(id, 'queued', asked), noEnhanced(id)], play, extra)

async function engineWorks(): Promise<boolean> {
  const engine = await (await import('../../lib/enhance')).loadEnhanceEngine()
  return engine.supported && !engine.broken
}

const waitEnhanced = <T extends HTMLElement>(get: () => T | null, timeout?: number) =>
  waitFor(() => { const el = get(); expect(el?.dataset.enhanced).toBe('true'); return el! }, timeout ? { timeout } : undefined)

async function expectFallback(el: HTMLElement, c: Scope) {
  const page = await page6(c)
  if (await engineWorks()) await waitEnhanced(() => enhancedCanvas(el), 60_000)
  else await expect(page).toBeVisible()
  await expect(serverImg(el)).toBeNull()
}

export const EnhanceAlways: Story = enhanceStory(1132, [withManifest({}, { enhance: 'always', enhanceMethod: 'a4k-s' })], async ({ canvas: c, canvasElement: el, userEvent: u }) => {
  await page6(c)
  if (!(await engineWorks())) return
  const enhanced = await waitEnhanced(() => enhancedCanvas(el), 60_000)
  await expect(enhanced).toHaveAccessibleName('Chapter 132 - page 6')
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  const b = s.getBoundingClientRect()
  await u.pointer({ keys: '[MouseLeft]', target: s, coords: { clientX: b.left + b.width / 2, clientY: b.top + b.height / 2 } })
  const hold = await c.findByRole('button', { name: 'Hold to compare' })
  await u.pointer({ keys: '[MouseLeft>]', target: hold })
  await waitFor(() => expect(hold).toHaveAttribute('aria-pressed', 'true'))
  await expect(enhanced).not.toBeVisible()
  await u.pointer({ keys: '[/MouseLeft]', target: hold })
  await waitFor(() => expect(hold).toHaveAttribute('aria-pressed', 'false'))
  await waitFor(() => expect(enhanced).toBeVisible())
})

const readyAsked: number[][] = []
export const ServerEnhanceReady: Story = enhanceStory(7711, [
  serverMethod(7711),
  enhanceAnswer(7711, 'ready', readyAsked),
  http.get(api('/reader/chapter/7711/page/:n/enhanced'), ({ params }) => HttpResponse.redirect(`/mock/page/7711/${Number(params.n) + 1}.svg`)),
], async ({ canvas: c, canvasElement: el }) => {
  await page6(c)
  const server = await waitEnhanced(() => serverImg(el))
  await expect(server.getAttribute('src')).toContain('/reader/chapter/7711/page/5/enhanced?model=span-s&v=v1')
  await expect(server.naturalWidth).toBeGreaterThan(0)
  await waitFor(() => expect(readyAsked[0]?.[0]).toBe(5))
  await waitFor(() => expect(c.getByRole('img', { name: 'Chapter 132 - page 6' })).toBe(server))
  await expect(enhancedCanvas(el)?.dataset.enhanced).toBe('false')

  const orig = el.querySelector<HTMLImageElement>('img.reader-region-image:not(.reader-enhanced-server)')!
  window.dispatchEvent(new KeyboardEvent('keydown', { key: 'h' }))
  await waitFor(() => expect(orig).toBeVisible())
  await expect(server).not.toBeVisible()
  window.dispatchEvent(new KeyboardEvent('keyup', { key: 'h' }))
  await waitFor(() => expect(server).toBeVisible())
})

const warmedPages = new Set<number>()
export const ServerEnhanceTurnShowsWarmedPage: Story = enhanceStory(7717, [
  serverMethod(7717),
  enhanceAnswer(7717, 'ready'),
  http.get(api('/reader/chapter/7717/page/:n/enhanced'), ({ params }) => {
    warmedPages.add(Number(params.n))
    return HttpResponse.redirect(`/mock/page/7717/${Number(params.n) + 1}.svg`)
  }),
], async ({ canvas: c, canvasElement: el }) => {
  await page6(c); await waitEnhanced(() => serverImg(el))
  await waitFor(() => expect(warmedPages.has(6) || performance.getEntriesByType('resource').some((e) => e.name.includes('/reader/chapter/7717/page/6/enhanced'))).toBe(true))
  await wait(200)
  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: ' ', bubbles: true }))
  await waitFor(() => expect(serverImg(el)?.getAttribute('src')).toContain('/page/6/'))
  const server = serverImg(el)
  await expect(server?.getAttribute('src')).toContain('/reader/chapter/7717/page/6/enhanced')
  await expect(server?.dataset.enhanced).toBe('true')
  await expect(el.querySelector<HTMLImageElement>('img.reader-region-image:not(.reader-enhanced-server)')?.style.visibility).toBe('hidden')
  await expect(el.querySelector('canvas.reader-enhanced[data-enhanced="true"]')).toBeNull()
}, { beforeEach: () => { performance.clearResourceTimings() } })

const waitingAsked: number[][] = []
export const ServerEnhanceWaiting: Story = queuedStory(7712, async ({ canvas: c, canvasElement: el }) => {
  await waitFor(() => expect(waitingAsked[0]?.slice(0, 2)).toEqual([5, 6]))
  await expectFallback(el, c)
  await waitFor(() => expect(el.querySelector('.reader-enhance-line')?.getAttribute('data-phase')).toBe('queued'))
  await expect(el.querySelector('.reader-enhance-status')).toBeNull()
  await expect(await c.findByText('Waiting for the server')).toBeInTheDocument()
}, {}, waitingAsked)

export const ServerEnhanceWaitingDetailed: Story = queuedStory(7719, async ({ canvasElement: el }) => {
  await waitFor(() => expect(el.querySelector('.reader-enhance-status')?.textContent).toContain('Waiting for the server'))
  await expect(el.querySelector('.reader-enhance-line')).toBeNull()
}, { enhanceProgress: 'detailed' })

export const ServerEnhanceWaitingHidden: Story = queuedStory(7720, async ({ canvas: c, canvasElement: el }) => {
  await expect(await c.findByText('Waiting for the server')).toBeInTheDocument()
  await expect(el.querySelector('.reader-enhance-line')).toBeNull()
  await expect(el.querySelector('.reader-enhance-status')).toBeNull()
  await waitFor(() => expect(el.querySelector('.reader-compare')?.getAttribute('data-phase')).toBe('queued'))
  await expect(el.querySelector('.reader-compare-button')).toHaveAttribute('data-busy')
}, { enhanceProgress: 'off' })

const plainAsked: number[][] = []
export const ServerEnhanceFallbackNone: Story = queuedStory(7716, async ({ canvas: c, canvasElement: el }) => {
  const page = await page6(c)
  await waitFor(() => expect(plainAsked[0]?.slice(0, 2)).toEqual([5, 6]))
  await wait(250); await expect(page).toBeVisible()
  await expect(el.querySelector('canvas.reader-enhanced[data-enhanced="true"]')).toBeNull()
  await expect(serverImg(el)).toBeNull()
}, { enhanceFallback: 'off' }, plainAsked)

const offAsked: number[][] = []
export const ServerEnhanceTierOff: Story = enhanceStory(7713, [serverMethod(7713, { enabled: false, models: [] }), enhanceAnswer(7713, 'ready', offAsked)], async ({ canvas: c, canvasElement: el }) => {
  await expectFallback(el, c); await wait(200); await expect(offAsked).toHaveLength(0)
})

const volumeAsked: number[][] = []
export const EnhanceSkippedForVolume: Story = enhanceStory(7718, [serverMethod(7718, undefined, {}, { tier: 'volume' }), enhanceAnswer(7718, 'ready', volumeAsked)], async ({ canvas: c, canvasElement: el }) => {
  const page = await page6(c); await wait(250); await expect(page).toBeVisible()
  await expect(volumeAsked).toHaveLength(0); await expect(enhancedCanvas(el)).toBeNull()
})

const unstretchedAsked: { pages: number[]; notWanted?: number[] }[] = []
export const ServerEnhanceAutoUnstretched: Story = enhanceStory(7714, [
  serverMethod(7714, undefined, { enhance: 'auto', fit: 'original', scale: 100 }),
  postEnhance<{ pages: number[]; notWanted?: number[] }>(7714, (b) => { unstretchedAsked.push(b); return { pages: [] } }),
  noEnhanced(7714),
], async ({ canvas: c, canvasElement: el }) => {
  await page6(c)
  await waitFor(() => expect(enhancedCanvas(el)).not.toBeNull())
  await waitFor(() => expect(unstretchedAsked.at(-1)?.notWanted).toContain(5))
  await wait(250); await expect(unstretchedAsked.flatMap((b) => b.pages)).toHaveLength(0)
})

const wholeAsked: { pages: number[]; wholeChapter?: boolean }[] = []
export const ServerEnhanceWholeChapter: Story = enhanceStory(7721, [
  serverMethod(7721, undefined, { enhanceWholeChapter: true }),
  postEnhance<{ pages: number[]; wholeChapter?: boolean }>(7721, (b) => { wholeAsked.push(b); return { pages: b.pages.map((page) => ({ page, state: 'queued' })) } }),
  noEnhanced(7721),
], async ({ canvas: c }) => {
  await page6(c)
  await waitFor(() => expect(wholeAsked.at(-1)?.pages).toHaveLength(18))
  await waitFor(() => expect(wholeAsked.at(-1)?.wholeChapter).toBe(true))
  await waitFor(() => expect(wholeAsked.at(-1)?.pages[0]).toBe(5))
  await waitFor(() => expect(wholeAsked.at(-1)?.pages.slice(-5)).toEqual([4, 3, 2, 1, 0]))
})

const stretchedAsked: number[][] = []
export const ServerEnhanceAutoStretched: Story = queuedStory(7715, async ({ canvas: c }) => {
  await page6(c)
  await waitFor(() => expect(stretchedAsked.find((p) => p.length > 0)?.[0]).toBe(5))
  await waitFor(() => expect(stretchedAsked.flat()).toContain(6))
  await waitFor(() => expect(stretchedAsked.every((p) => p.length <= 12 && p.every((n) => n >= 5))).toBe(true))
}, { enhance: 'auto', fit: 'original', scale: 200 }, stretchedAsked, { beforeEach: () => { stretchedAsked.length = 0 } })
