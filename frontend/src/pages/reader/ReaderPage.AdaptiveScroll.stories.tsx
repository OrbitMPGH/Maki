import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor } from 'storybook/test'
import { getJson } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import { route, type Scope } from '../../../.storybook/storyHelpers'
import ReaderPage from './ReaderPage'

const open3040 = route('/read/:chapterId', ['/read/3040'])

const meta = {
  title: 'Pages/Reader/ReaderPage/Adaptive Scroll',
  component: ReaderPage,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen', ...open3040 },
} satisfies Meta<typeof ReaderPage>

export default meta
type Story = StoryObj<typeof meta>
type User = Parameters<NonNullable<Story['play']>>[0]['userEvent']

const GAP = 36

const disableIdle = () => {
  const orig = window.requestIdleCallback
  window.requestIdleCallback = () => 0
  return () => { window.requestIdleCallback = orig }
}

async function warm(canvas: Scope, pages: number[], idle = true) {
  for (const p of pages) {
    const img = await canvas.findByRole('img', { name: `Chapter 40 - page ${p}` })
    await waitFor(() => expect(img).toHaveAttribute('data-loaded', 'true'))
  }
  if (idle) for (let i = 0; i < pages.length; i++) await new Promise<void>((r) => requestIdleCallback(() => r(), { timeout: 200 }))
}

interface Ctx {
  c: Scope
  el: HTMLElement
  u: User
  s: HTMLElement
  h: number
  start: number
  at: (top: number, tol?: number) => Promise<void>
  go: (key: '{PageDown}' | '{PageUp}', top: number, tol?: number) => Promise<void>
}

const scrollStory = (version: string, run: (ctx: Ctx) => Promise<void>, opts?: { gap?: number; pages?: number[]; noIdle?: boolean }): Story => ({
  parameters: {
    ...open3040,
    msw: [
      getJson('/reader/chapter/:id', {
        ...chapters[3040],
        pageVersion: version,
        prefs: { ...chapters[3040].prefs, fit: 'width', maxWidth: 400, pageGap: opts?.gap ?? 0, adaptiveScroll: true, chapterBanner: false },
      }),
    ],
  },
  ...(opts?.noIdle ? { beforeEach: disableIdle } : {}),
  play: async ({ canvas: c, canvasElement: el, userEvent: u }) => {
    await warm(c, opts?.pages ?? [1, 2, 3], !opts?.noIdle)
    const s = el.querySelector<HTMLElement>('.reader-surface')!
    const at = (top: number, tol = 6) => waitFor(() => expect(Math.abs(s.scrollTop - top)).toBeLessThan(tol))
    const go = async (key: '{PageDown}' | '{PageUp}', top: number, tol?: number) => { await u.keyboard(key); await at(top, tol) }
    await run({ c, el, u, s, h: s.clientHeight, start: s.scrollTop, at, go })
  },
})

export const AdaptiveScrolling: Story = scrollStory('adaptive-scrolling', async ({ c, s, h, start, go }) => {
  const stop1 = start + (500 + 1245 + GAP - h) / 2
  const stop2 = start + (1570 + 2170 + GAP * 3 - h) / 2
  await go('{PageDown}', stop1)
  await go('{PageUp}', start)
  await go('{PageDown}', stop1)
  await warm(c, [2, 3])
  await go('{PageDown}', stop2)
  await warm(c, [4, 5])
  await go('{PageDown}', start + 2430 + GAP * 3 - 7)

  s.dispatchEvent(new WheelEvent('wheel', { deltaY: -1 }))
  s.scrollTop = start + 2250 + GAP * 2
  await warm(c, [2, 3])
  await go('{PageUp}', stop2)

  s.dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
  const tallEnd = start + 4240 + GAP * 5
  const far = tallEnd - h * 2 - 40
  s.scrollTop = far
  await warm(c, [4, 5, 6])
  await go('{PageDown}', far + h * 0.85)

  s.dispatchEvent(new WheelEvent('wheel', { deltaY: 1 }))
  const near = tallEnd - h * 1.6
  s.scrollTop = near
  await warm(c, [4, 5, 6])
  await go('{PageDown}', tallEnd + 7 - h)
  await expect(s.scrollTop).toBeLessThanOrEqual(near + h)
}, { gap: GAP })

export const AdaptiveScrollingAcrossWhitespace: Story = scrollStory('adaptive-wide-gutter', async ({ h, start, go }) => {
  const centered = start + (1230 + 2030 - h) / 2
  await expect(centered - start).toBeGreaterThan(h)
  await go('{PageDown}', centered)
}, { noIdle: true })

export const AdaptiveScrollingTallPanelAfterGutter: Story = scrollStory('adaptive-tall-after-gutter', async ({ h, start, go }) => {
  await expect(h).toBeGreaterThan(500)
  await expect(h).toBeLessThan(1100)
  await go('{PageDown}', start + 1100 - 7)
})

export const AdaptiveScrollingReversalAcrossHeightShift: Story = scrollStory('adaptive-scrolling', async ({ el, u, s, h, start, go }) => {
  const stop1 = start + (500 + 1245 + GAP - h) / 2
  const stop2 = start + (1570 + 2170 + GAP * 3 - h) / 2
  await go('{PageDown}', stop1)
  await go('{PageDown}', stop2)

  const beforeH = s.scrollHeight
  el.querySelector<HTMLImageElement>('img[data-page="5"]')!.style.height = '1400px'
  await expect(s.scrollHeight).not.toBe(beforeH)

  await go('{PageUp}', stop1)
  await go('{PageUp}', start)
  await go('{PageDown}', stop1)
  await go('{PageDown}', stop2)

  await u.keyboard('{PageDown}')
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(stop2 + 200))
  const stop3 = s.scrollTop

  const above = el.querySelector<HTMLImageElement>('img[data-page="0"]')!
  const delta = 120
  above.style.height = `${above.getBoundingClientRect().height + delta}px`
  if (Math.abs(s.scrollTop - stop3) < delta / 2) s.scrollTop = stop3 + delta

  await go('{PageUp}', stop2 + delta)
  await u.keyboard('{PageUp}')
  await waitFor(() => expect(s.scrollTop).toBeLessThan(stop2 + delta - 100))
}, { gap: GAP })

export const AdaptiveScrollingPastelPatternedBackground: Story = scrollStory('adaptive-pastel-confetti', async ({ u, s, h, start }) => {
  await u.keyboard('{PageDown}')
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(start + 400))
  const stop1 = s.scrollTop
  await expect(stop1).toBeLessThanOrEqual(start + h + 1)
  await expect(stop1).toBeLessThanOrEqual(start + 1140)
  await expect(stop1 + h).toBeGreaterThanOrEqual(start + 1440)
  await expect(stop1 + h).toBeLessThanOrEqual(start + 1585)

  await u.keyboard('{PageDown}')
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(stop1 + 400))
  await expect(s.scrollTop).toBeLessThanOrEqual(start + 1580)
  await expect(s.scrollTop + h).toBeGreaterThanOrEqual(start + 2180)
})

export const AdaptiveScrollingVerticalFade: Story = scrollStory('adaptive-vertical-fade', async ({ h, start, go }) => {
  await go('{PageDown}', start + (1120 + 1740 - h) / 2, 8)
})

export const AdaptiveScrollingTallPanelTailPairing: Story = scrollStory('adaptive-tall-tail-pair', async ({ u, s, h, start, go }) => {
  await go('{PageDown}', start + 820 - 7)
  const stop1 = s.scrollTop
  await u.keyboard('{PageDown}')
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(stop1 + h * 0.5))
  await expect(s.scrollTop).toBeLessThanOrEqual(stop1 + h - 32)
  await expect(s.scrollTop + h).toBeGreaterThanOrEqual(start + 2320)
})

export const AdaptiveScrollingSyncSamplesAhead: Story = scrollStory('adaptive-scrolling', async ({ h, start, go }) => {
  await go('{PageDown}', start + (500 + 1245 + GAP - h) / 2)
}, { gap: GAP, noIdle: true })

export const AdaptiveScrollingFadeCaptionBeforeTallPanel: Story = scrollStory('adaptive-fade-caption', async ({ u, s, h, start, go }) => {
  await u.keyboard('{PageDown}')
  await waitFor(() => expect(s.scrollTop).toBeGreaterThan(start + 200))
  await expect(s.scrollTop).toBeLessThan(start + 1100 - 150)
  await expect(s.scrollTop + h).toBeGreaterThanOrEqual(start + 1140)
  await expect(s.scrollTop + h).toBeLessThanOrEqual(start + 1440 + 1)
  await go('{PageDown}', start + 1440 - 7)
  await go('{PageDown}', start + 2800 + 7 - h)
}, { pages: [1, 2, 3, 4] })
