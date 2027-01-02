import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { api } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'

let lastScan = 0

const meta = {
  title: 'Pages/Reader/ReaderPage/Adaptive Scroll',
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: {
    layout: 'fullscreen',
    router: { path: '/read/:chapterId', initialEntries: ['/read/3040'] },
  },
  // The scan for gutters runs in idle time, which a busy machine may not have. Here it runs right away.
  beforeEach: () => {
    const { requestIdleCallback, cancelIdleCallback } = window
    window.requestIdleCallback = (run) => {
      lastScan = performance.now()
      return window.setTimeout(() => run({ didTimeout: true, timeRemaining: () => 0 }))
    }
    window.cancelIdleCallback = (id) => window.clearTimeout(id)
    return () => { Object.assign(window, { requestIdleCallback, cancelIdleCallback }) }
  },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>

const open = (chapterId: number) => ({ router: { path: '/read/:chapterId', initialEntries: [`/read/${chapterId}`] } })
const withManifest = (manifest: ReaderManifest) => http.get(api('/reader/chapter/:id'), () => HttpResponse.json(manifest))
const adaptivePageGap = 36

async function warmAdaptivePages(
  canvas: { findByRole: <T extends HTMLElement = HTMLElement>(role: string, options: { name: string }) => Promise<T> },
  ...pages: number[]
) {
  for (const page of pages) {
    const image = await canvas.findByRole<HTMLImageElement>('img', { name: `Chapter 40 - page ${page}` })
    await waitFor(() => expect(image).toHaveAttribute('data-loaded', 'true'))
  }
  // Each scanned piece queues the next one, and a scroll holds the scan back for 160 ms.
  const from = performance.now()
  while (performance.now() - Math.max(from, lastScan) < 200) await new Promise((resolve) => setTimeout(resolve, 20))
}

/** A turn onto pages not scanned yet scans them itself, for at most 32 ms: too short on a busy machine. */
async function withStoppedClock(turn: () => Promise<unknown>) {
  const now = performance.now()
  performance.now = () => now
  try {
    await turn()
  } finally {
    Reflect.deleteProperty(performance, 'now')
  }
}

export const AdaptiveScrolling: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-scrolling',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: adaptivePageGap,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    await warmAdaptivePages(canvas, 1, 2, 3)
    const start = surface.scrollTop
    const firstStop = start + (500 + 1245 + adaptivePageGap - height) / 2
    const secondStop = start + (1570 + 2170 + adaptivePageGap * 3 - height) / 2
    const at = (top: number) => waitFor(() => expect(Math.abs(surface.scrollTop - top)).toBeLessThan(6))

    await userEvent.keyboard('{PageDown}')
    await at(firstStop)
    await userEvent.keyboard('{PageUp}')
    await at(start)
    await userEvent.keyboard('{PageDown}')
    await at(firstStop)
    await warmAdaptivePages(canvas, 2, 3)
    await userEvent.keyboard('{PageDown}')
    await at(secondStop)
    await warmAdaptivePages(canvas, 4, 5)
    await userEvent.keyboard('{PageDown}')
    // The tall panel after the gutter extends beyond the warmed pages, so it opens at its top.
    await at(start + 2430 + adaptivePageGap * 3 - 7)

    // Start inside the gutter behind the second panel so Up has to frame it independently.
    surface.dispatchEvent(new WheelEvent('wheel', { deltaY: -1 }))
    surface.scrollTop = start + 2250 + adaptivePageGap * 2
    await warmAdaptivePages(canvas, 2, 3)
    await userEvent.keyboard('{PageUp}')
    await at(secondStop)

    // The tall panel cannot fit. Aligning its end from here would skip art below the screen, so the turn is the plain step.
    surface.dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
    const tallEnd = start + 4240 + adaptivePageGap * 5
    const farFromEnd = tallEnd - height * 2 - 40
    surface.scrollTop = farFromEnd
    await warmAdaptivePages(canvas, 4, 5, 6)
    await userEvent.keyboard('{PageDown}')
    await at(farFromEnd + height * 0.85)

    // With the end inside the next screen, the turn lines it up without passing the old bottom edge.
    surface.dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
    const nearEnd = tallEnd - height * 1.6
    surface.scrollTop = nearEnd
    await warmAdaptivePages(canvas, 4, 5, 6)
    await userEvent.keyboard('{PageDown}')
    await at(tallEnd + 7 - height)
    await expect(surface.scrollTop).toBeLessThanOrEqual(nearEnd + height)
  },
}

export const AdaptiveScrollingAcrossWhitespace: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-wide-gutter',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  beforeEach: () => {
    const requestIdle = window.requestIdleCallback
    window.requestIdleCallback = () => 0
    return () => { window.requestIdleCallback = requestIdle }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    for (const page of [1, 2, 3]) {
      const image = await canvas.findByRole('img', { name: `Chapter 40 - page ${page}` })
      await waitFor(() => expect(image).toHaveAttribute('data-loaded', 'true'))
    }
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop
    const centered = start + (1230 + 2030 - height) / 2
    await expect(centered - start).toBeGreaterThan(height)

    await withStoppedClock(() => userEvent.keyboard('{PageDown}'))
    await waitFor(() => expect(Math.abs(surface.scrollTop - centered)).toBeLessThan(6))
  },
}

/** A panel taller than the screen, past a gutter the screen's bottom edge sits in, opens at its top. */
export const AdaptiveScrollingTallPanelAfterGutter: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-tall-after-gutter',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop
    await expect(height).toBeGreaterThan(500)
    await expect(height).toBeLessThan(1100)

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - (start + 1100 - 7))).toBeLessThan(6))
  },
}

/** Page resizes below, above, or on the anchored page keep reversal accurate or invalidate cleanly. */
export const AdaptiveScrollingReversalAcrossHeightShift: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-scrolling',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: adaptivePageGap,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop
    const firstStop = start + (500 + 1245 + adaptivePageGap - height) / 2
    const secondStop = start + (1570 + 2170 + adaptivePageGap * 3 - height) / 2
    const at = (top: number) => waitFor(() => expect(Math.abs(surface.scrollTop - top)).toBeLessThan(6))

    await userEvent.keyboard('{PageDown}')
    await at(firstStop)
    await userEvent.keyboard('{PageDown}')
    await at(secondStop)

    // 1. A lazy page below the viewport changes scrollHeight: reversal still hits every saved stop.
    const belowPage = canvasElement.querySelector<HTMLImageElement>('img[data-page="5"]')!
    const beforeScrollHeight = surface.scrollHeight
    belowPage.style.height = '1400px'
    await expect(surface.scrollHeight).not.toBe(beforeScrollHeight)

    await userEvent.keyboard('{PageUp}')
    await at(firstStop)
    await userEvent.keyboard('{PageUp}')
    await at(start)
    await userEvent.keyboard('{PageDown}')
    await at(firstStop)
    await userEvent.keyboard('{PageDown}')
    await at(secondStop)

    // 2. A page strictly above the anchored page grows: Up still lands on the shifted stop,
    //    then popping a stop anchored on the resized page invalidates cleanly and frames upward.
    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(secondStop + 200))
    const thirdStop = surface.scrollTop

    const abovePage = canvasElement.querySelector<HTMLImageElement>('img[data-page="0"]')!
    const delta = 120
    abovePage.style.height = `${abovePage.getBoundingClientRect().height + delta}px`
    // Match scroll anchoring if headless mode did not shift scrollTop automatically.
    if (Math.abs(surface.scrollTop - thirdStop) < delta / 2) surface.scrollTop = thirdStop + delta

    await userEvent.keyboard('{PageUp}')
    await at(secondStop + delta)

    await userEvent.keyboard('{PageUp}')
    await waitFor(() => expect(surface.scrollTop).toBeLessThan(secondStop + delta - 100))
  },
}

/** A bright pastel confetti background between narration boxes produces clean stops without skipping unseen rows. */
export const AdaptiveScrollingPastelPatternedBackground: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-pastel-confetti',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(start + 400))
    const stop1 = surface.scrollTop
    // Must not skip unseen pastel background past the old bottom edge, must show Box 2 [1140..1440] whole,
    // and must not slice Panel 2 [1580..2180].
    await expect(stop1).toBeLessThanOrEqual(start + height + 1)
    await expect(stop1).toBeLessThanOrEqual(start + 1140)
    await expect(stop1 + height).toBeGreaterThanOrEqual(start + 1440)
    await expect(stop1 + height).toBeLessThanOrEqual(start + 1585)

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(stop1 + 400))
    const stop2 = surface.scrollTop
    await expect(stop2).toBeLessThanOrEqual(start + 1580)
    await expect(stop2 + height).toBeGreaterThanOrEqual(start + 2180)
  },
}

/** A steep white-to-black vertical scene fade (> 16 RGB levels/row) is crossed as one strict gutter. */
export const AdaptiveScrollingVerticalFade: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-vertical-fade',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop
    const centered = start + (1120 + 1740 - height) / 2

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - centered)).toBeLessThan(8))
  },
}

/** After top-aligning a 1.15H tall panel, the next turn pairs its short unseen tail with the panel below instead of micro-scrolling. */
export const AdaptiveScrollingTallPanelTailPairing: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-tall-tail-pair',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - (start + 820 - 7))).toBeLessThan(6))
    const stop1 = surface.scrollTop

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(stop1 + height * 0.5))
    const stop2 = surface.scrollTop
    // Keeps the unseen bottom tail of Panel 2 [820..1740] on screen with overlap AND frames all of Panel 3 [1880..2320].
    await expect(stop2).toBeLessThanOrEqual(stop1 + height - 32)
    await expect(stop2 + height).toBeGreaterThanOrEqual(start + 2320)
  },
}

/** Without idle pre-warming, a PageDown triggers synchronous sampling ahead instead of taking a short coverage-clipped step. */
export const AdaptiveScrollingSyncSamplesAhead: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-scrolling',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: adaptivePageGap,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  beforeEach: () => {
    const requestIdle = window.requestIdleCallback
    window.requestIdleCallback = () => 0
    return () => { window.requestIdleCallback = requestIdle }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    for (const page of [1, 2, 3]) {
      const image = await canvas.findByRole('img', { name: `Chapter 40 - page ${page}` })
      await waitFor(() => expect(image).toHaveAttribute('data-loaded', 'true'))
    }
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop
    const firstStop = start + (500 + 1245 + adaptivePageGap - height) / 2

    await withStoppedClock(() => userEvent.keyboard('{PageDown}'))
    await waitFor(() => expect(Math.abs(surface.scrollTop - firstStop)).toBeLessThan(6))
  },
}

/** A short text caption inside a scene fade before a tall panel stays framed in view instead of being pinned to the top edge while slicing the tall panel. */
export const AdaptiveScrollingFadeCaptionBeforeTallPanel: Story = {
  parameters: {
    ...open(3040),
    msw: [
      withManifest({
        ...chapters[3040],
        pageVersion: 'adaptive-fade-caption',
        prefs: {
          ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: 0,
          adaptiveScroll: true, chapterBanner: false,
        },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await warmAdaptivePages(canvas, 1, 2, 3, 4)
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const height = surface.clientHeight
    const start = surface.scrollTop

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(start + 200))
    const stop1 = surface.scrollTop
    // Caption [1100..1140] must not be jammed to the top bezel, and Tall Panel [1440..2800] must not be sliced.
    await expect(stop1).toBeLessThan(start + 1100 - 150)
    await expect(stop1 + height).toBeGreaterThanOrEqual(start + 1140)
    await expect(stop1 + height).toBeLessThanOrEqual(start + 1440 + 1)

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - (start + 1440 - 7))).toBeLessThan(6))

    await userEvent.keyboard('{PageDown}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - (start + 2800 + 7 - height))).toBeLessThan(6))
  },
}
