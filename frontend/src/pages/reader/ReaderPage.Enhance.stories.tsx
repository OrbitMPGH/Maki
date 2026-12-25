import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderManifest, ServerPageState } from '../../api/reader'
import ReaderPage from './ReaderPage'
import type { ReaderPrefs } from './prefs'

const meta = {
  title: 'Pages/Reader/ReaderPage/Enhance',
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { path: '/read/:chapterId', initialEntries: ['/read/1132'] },
  },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>

const open = (chapterId: number) => ({ router: { path: '/read/:chapterId', initialEntries: [`/read/${chapterId}`] } })
const withManifest = (manifest: ReaderManifest) => http.get(api('/reader/chapter/:id'), () => HttpResponse.json(manifest))
type PlayArgs = Parameters<NonNullable<Story['play']>>[0]

async function summonChrome({ canvasElement, userEvent }: Pick<PlayArgs, 'canvasElement' | 'userEvent'>) {
  const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')
  if (!surface) throw new Error('The reader surface did not render')
  const box = surface.getBoundingClientRect()
  await userEvent.pointer({
    keys: '[MouseLeft]',
    target: surface,
    coords: { clientX: box.left + box.width / 2, clientY: box.top + box.height / 2 },
  })
}

/** Enhance Always from the resolved prefs: the page is drawn by the engine, and the toolbar's hold button shows the original. */
export const EnhanceAlways: Story = {
  parameters: {
    ...open(1132),
    msw: [
      withManifest({
        ...chapters[1132],
        prefs: { ...chapters[1132].prefs, enhance: 'always', enhanceMethod: 'a4k-s' },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    const { loadEnhanceEngine } = await import('../../lib/enhance')
    const engine = await loadEnhanceEngine()
    if (!engine.supported || engine.broken) return
    const enhanced = await waitFor(
      () => {
        const element = canvasElement.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')
        expect(element?.dataset.enhanced).toBe('true')
        return element!
      },
      { timeout: 60_000 },
    )
    await expect(enhanced).toHaveAccessibleName('Chapter 132 - page 6')

    await summonChrome({ canvasElement, userEvent })
    const hold = await canvas.findByRole('button', { name: 'Hold to compare' })
    await userEvent.pointer({ keys: '[MouseLeft>]', target: hold })
    await waitFor(() => expect(hold).toHaveAttribute('aria-pressed', 'true'))
    await expect(enhanced).not.toBeVisible()
    await userEvent.pointer({ keys: '[/MouseLeft]', target: hold })
    await waitFor(() => expect(hold).toHaveAttribute('aria-pressed', 'false'))
    await waitFor(() => expect(enhanced).toBeVisible())
  },
}

const serverMethod = (
  chapterId: number,
  enhanceServer = chapters[1132].enhanceServer,
  prefs: Partial<ReaderPrefs> = {},
) =>
  withManifest({
    ...chapters[1132],
    chapterId,
    // The small network: each story starts the browser upscaler afresh, and without a GPU its shaders compile on the CPU.
    prefs: { ...chapters[1132].prefs, enhance: 'always', enhanceMethod: 'server:span-s', enhanceFallback: 'a4k-s', ...prefs },
    enhanceServer,
  })

/** Answers the window POST with one state for every page, and keeps what was asked for. */
const enhanceAnswer = (chapterId: number, state: ServerPageState, asked: number[][] = []) =>
  http.post(api(`/reader/chapter/${chapterId}/enhance`), async ({ request }) => {
    const { pages } = (await request.json()) as { pages: number[] }
    asked.push(pages)
    return HttpResponse.json({ pages: pages.map((page) => ({ page, state })) })
  })

async function engineWorks(): Promise<boolean> {
  const { loadEnhanceEngine } = await import('../../lib/enhance')
  const engine = await loadEnhanceEngine()
  return engine.supported && !engine.broken
}

/** Shows the browser fallback where the engine runs, else the plain page, and never a server image. */
async function expectFallback(canvasElement: HTMLElement, canvas: PlayArgs['canvas']) {
  const page = await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
  if (await engineWorks()) {
    await waitFor(
      () => expect(canvasElement.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')?.dataset.enhanced).toBe('true'),
      { timeout: 60_000 },
    )
  } else {
    await expect(page).toBeVisible()
  }
  await expect(canvasElement.querySelector('img.reader-enhanced-server')).toBeNull()
}

const readyAsked: number[][] = []

/** SPAN-S with every page upscaled already: the server's image replaces the page once decoded, and compare still shows the original. */
export const ServerEnhanceReady: Story = {
  parameters: {
    ...open(7711),
    msw: [
      serverMethod(7711),
      enhanceAnswer(7711, 'ready', readyAsked),
      http.get(api('/reader/chapter/7711/page/:n/enhanced'), ({ params }) => HttpResponse.redirect(`/mock/page/7711/${Number(params.n) + 1}.svg`)),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    const server = await waitFor(() => {
      const element = canvasElement.querySelector<HTMLImageElement>('img.reader-enhanced-server')
      expect(element?.dataset.enhanced).toBe('true')
      return element!
    })
    await expect(server.getAttribute('src')).toContain('/reader/chapter/7711/page/5/enhanced?model=span-s&v=v1')
    await expect(server.naturalWidth).toBeGreaterThan(0)
    await waitFor(() => expect(readyAsked[0]?.[0]).toBe(5))
    await waitFor(() => expect(canvas.getByRole('img', { name: 'Chapter 132 - page 6' })).toBe(server))
    await expect(canvasElement.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')?.dataset.enhanced).toBe('false')

    const original = canvasElement.querySelector<HTMLImageElement>('img.reader-region-image:not(.reader-enhanced-server)')!
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'h' }))
    await waitFor(() => expect(original).toBeVisible())
    await expect(server).not.toBeVisible()
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'h' }))
    await waitFor(() => expect(server).toBeVisible())
  },
}

const warmedPages = new Set<number>()

/** A page turn onto a page warmed ahead shows its server upscale in the first frame, never the fallback or the plain page. */
export const ServerEnhanceTurnShowsWarmedPage: Story = {
  beforeEach: () => {
    performance.clearResourceTimings()
  },
  parameters: {
    ...open(7717),
    msw: [
      serverMethod(7717),
      enhanceAnswer(7717, 'ready'),
      http.get(api('/reader/chapter/7717/page/:n/enhanced'), ({ params }) => {
        warmedPages.add(Number(params.n))
        return HttpResponse.redirect(`/mock/page/7717/${Number(params.n) + 1}.svg`)
      }),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() =>
      expect(canvasElement.querySelector<HTMLImageElement>('img.reader-enhanced-server')?.dataset.enhanced).toBe('true'),
    )
    await waitFor(() =>
      expect(
        warmedPages.has(6) ||
          performance.getEntriesByType('resource').some((e) => e.name.includes('/reader/chapter/7717/page/6/enhanced')),
      ).toBe(true),
    )
    await new Promise((resolve) => setTimeout(resolve, 200))

    document.body.dispatchEvent(new KeyboardEvent('keydown', { key: ' ', bubbles: true }))
    // The old page stays up until the next one can paint, so the first page shown after the swap is
    // what the reader sees first.
    await waitFor(() =>
      expect(canvasElement.querySelector('img.reader-enhanced-server')?.getAttribute('src')).toContain('/page/6/'),
    )
    const server = canvasElement.querySelector<HTMLImageElement>('img.reader-enhanced-server')
    const plain = canvasElement.querySelector<HTMLImageElement>('img.reader-region-image:not(.reader-enhanced-server)')
    await expect(server?.getAttribute('src')).toContain('/reader/chapter/7717/page/6/enhanced')
    await expect(server?.dataset.enhanced).toBe('true')
    await expect(plain?.style.visibility).toBe('hidden')
    await expect(canvasElement.querySelector('canvas.reader-enhanced[data-enhanced="true"]')).toBeNull()
  },
}

const waitingAsked: number[][] = []

/** Still queued on the server and not in its cache: the reader asks for the window and shows the fallback meanwhile. */
export const ServerEnhanceWaiting: Story = {
  parameters: {
    ...open(7712),
    msw: [
      serverMethod(7712),
      enhanceAnswer(7712, 'queued', waitingAsked),
      http.get(api('/reader/chapter/7712/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await waitFor(() => expect(waitingAsked[0]?.slice(0, 2)).toEqual([5, 6]))
    await expectFallback(canvasElement, canvas)
    await waitFor(() => expect(canvasElement.querySelector('.reader-enhance-line')?.getAttribute('data-phase')).toBe('queued'))
    await expect(canvasElement.querySelector('.reader-enhance-status')).toBeNull()
    await expect(await canvas.findByText('Waiting for the server')).toBeInTheDocument()
  },
}

/** The detailed style: the labelled pill over the page instead of the edge line. */
export const ServerEnhanceWaitingDetailed: Story = {
  parameters: {
    ...open(7719),
    msw: [
      serverMethod(7719, undefined, { enhanceProgress: 'detailed' }),
      enhanceAnswer(7719, 'queued'),
      http.get(api('/reader/chapter/7719/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvasElement }) => {
    await waitFor(() => expect(canvasElement.querySelector('.reader-enhance-status')?.textContent).toContain('Waiting for the server'))
    await expect(canvasElement.querySelector('.reader-enhance-line')).toBeNull()
  },
}

/** Hidden: nothing over the page, the toolbar's compare button still shows the wait once the bars are up. */
export const ServerEnhanceWaitingHidden: Story = {
  parameters: {
    ...open(7720),
    msw: [
      serverMethod(7720, undefined, { enhanceProgress: 'off' }),
      enhanceAnswer(7720, 'queued'),
      http.get(api('/reader/chapter/7720/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await expect(await canvas.findByText('Waiting for the server')).toBeInTheDocument()
    await expect(canvasElement.querySelector('.reader-enhance-line')).toBeNull()
    await expect(canvasElement.querySelector('.reader-enhance-status')).toBeNull()
    await waitFor(() => expect(canvasElement.querySelector('.reader-compare')?.getAttribute('data-phase')).toBe('queued'))
    await expect(canvasElement.querySelector('.reader-compare-button')).toHaveAttribute('data-busy')
  },
}

const plainAsked: number[][] = []

/** Still queued, with the fallback set to None: the plain page shows until the server's upscale is ready. */
export const ServerEnhanceFallbackNone: Story = {
  parameters: {
    ...open(7716),
    msw: [
      serverMethod(7716, undefined, { enhanceFallback: 'off' }),
      enhanceAnswer(7716, 'queued', plainAsked),
      http.get(api('/reader/chapter/7716/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    const page = await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() => expect(plainAsked[0]?.slice(0, 2)).toEqual([5, 6]))
    await new Promise((resolve) => setTimeout(resolve, 250))
    await expect(page).toBeVisible()
    await expect(canvasElement.querySelector('canvas.reader-enhanced[data-enhanced="true"]')).toBeNull()
    await expect(canvasElement.querySelector('img.reader-enhanced-server')).toBeNull()
  },
}

const offAsked: number[][] = []

/** The admin switched the server tier off: the fallback stands in and nothing is asked of the server. */
export const ServerEnhanceTierOff: Story = {
  parameters: {
    ...open(7713),
    msw: [serverMethod(7713, { enabled: false, models: [] }), enhanceAnswer(7713, 'ready', offAsked)],
  },
  play: async ({ canvas, canvasElement }) => {
    await expectFallback(canvasElement, canvas)
    await new Promise((resolve) => setTimeout(resolve, 200))
    await expect(offAsked).toHaveLength(0)
  },
}

const volumeAsked: number[][] = []

/** SPAN-S on a digital volume, which the default prefs skip: the plain page shows and nothing is asked of the server. */
export const EnhanceSkippedForVolume: Story = {
  parameters: {
    ...open(7718),
    msw: [
      withManifest({
        ...chapters[1132],
        chapterId: 7718,
        tier: 'volume',
        prefs: { ...chapters[1132].prefs, enhance: 'always', enhanceMethod: 'server:span-s' },
      }),
      enhanceAnswer(7718, 'ready', volumeAsked),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    const page = await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await new Promise((resolve) => setTimeout(resolve, 250))
    await expect(page).toBeVisible()
    await expect(volumeAsked).toHaveLength(0)
    await expect(canvasElement.querySelector('canvas.reader-enhanced')).toBeNull()
  },
}

const unstretchedAsked: { pages: number[]; notWanted?: number[] }[] = []

/** Auto with SPAN-S and the page shown at 1:1: nothing is stretched, so no page is asked for and the pages measured plain go as `notWanted`, which drops what the previous chapter queued ahead. */
export const ServerEnhanceAutoUnstretched: Story = {
  parameters: {
    ...open(7714),
    msw: [
      serverMethod(7714, undefined, { enhance: 'auto', fit: 'original', scale: 100 }),
      http.post(api('/reader/chapter/7714/enhance'), async ({ request }) => {
        unstretchedAsked.push((await request.json()) as { pages: number[]; notWanted?: number[] })
        return HttpResponse.json({ pages: [] })
      }),
      http.get(api('/reader/chapter/7714/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() => expect(canvasElement.querySelector('canvas.reader-enhanced')).not.toBeNull())
    await waitFor(() => expect(unstretchedAsked.at(-1)?.notWanted).toContain(5))
    await new Promise((resolve) => setTimeout(resolve, 250))
    await expect(unstretchedAsked.flatMap((body) => body.pages)).toHaveLength(0)
  },
}

const wholeAsked: { pages: number[]; wholeChapter?: boolean }[] = []

/** Whole chapter: the window goes first, then every other page of the chapter, ahead before behind. */
export const ServerEnhanceWholeChapter: Story = {
  parameters: {
    ...open(7721),
    msw: [
      serverMethod(7721, undefined, { enhanceWholeChapter: true }),
      http.post(api('/reader/chapter/7721/enhance'), async ({ request }) => {
        const body = (await request.json()) as { pages: number[]; wholeChapter?: boolean }
        wholeAsked.push(body)
        return HttpResponse.json({ pages: body.pages.map((page) => ({ page, state: 'queued' })) })
      }),
      http.get(api('/reader/chapter/7721/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  play: async ({ canvas }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() => expect(wholeAsked.at(-1)?.pages).toHaveLength(18))
    await waitFor(() => expect(wholeAsked.at(-1)?.wholeChapter).toBe(true))
    await waitFor(() => expect(wholeAsked.at(-1)?.pages[0]).toBe(5))
    await waitFor(() => expect(wholeAsked.at(-1)?.pages.slice(-5)).toEqual([4, 3, 2, 1, 0]))
  },
}

const stretchedAsked: number[][] = []

/** Auto with SPAN-S at 200%: the page on screen is asked for first, then the pages ahead of the same size. */
export const ServerEnhanceAutoStretched: Story = {
  parameters: {
    ...open(7715),
    msw: [
      serverMethod(7715, undefined, { enhance: 'auto', fit: 'original', scale: 200 }),
      enhanceAnswer(7715, 'queued', stretchedAsked),
      http.get(api('/reader/chapter/7715/page/:n/enhanced'), () => new HttpResponse(null, { status: 404 })),
    ],
  },
  beforeEach: () => {
    stretchedAsked.length = 0
  },
  play: async ({ canvas }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    // A chapter's first request goes out even when empty; on a slow runner it can beat the measurement.
    await waitFor(() => expect(stretchedAsked.find((pages) => pages.length > 0)?.[0]).toBe(5))
    await waitFor(() => expect(stretchedAsked.flat()).toContain(6))
    await waitFor(() => expect(stretchedAsked.every((pages) => pages.length <= 12 && pages.every((page) => page >= 5))).toBe(true))
  },
}
