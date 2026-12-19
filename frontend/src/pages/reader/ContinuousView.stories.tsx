import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, type Mock } from 'storybook/test'
import { emptyApi } from '../../../.storybook/mocks/api'
import { pageUrlsFor } from '../../../.storybook/mocks/entry/fixtures'
import { calledTimes, calledWith, noText, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { toneFilter } from './prefs'
import ContinuousView from './ContinuousView'

const meta = {
  component: ContinuousView,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    urls: pageUrlsFor(3040, 12), page: 0, onPageChange: fn(), seekVersion: 0, onPastEnd: fn(),
    onEnhanceRange: fn(), hasNext: true, fit: 'width', scale: 100, gap: 0, label: 'Chapter 40',
  },
  decorators: [(Story) => <div className="reader-root"><div className="reader-surface" data-scroll="vertical"><Story /></div></div>],
} satisfies Meta<typeof ContinuousView>

export default meta
type Story = StoryObj<typeof meta>

const wait = (ms: number) => new Promise((r) => setTimeout(r, ms))
const wheel = (el: HTMLElement, deltaY: number, times = 1) => {
  for (let i = 0; i < times; i++) el.dispatchEvent(new WheelEvent('wheel', { deltaY, bubbles: true }))
}
const compareKey = (type: 'keydown' | 'keyup') => window.dispatchEvent(new KeyboardEvent(type, { key: 'h' }))
const ENGINE_TIMEOUT = 60_000

async function engineWorks(): Promise<boolean> {
  const { loadEnhanceEngine } = await import('../../lib/enhance')
  const engine = await loadEnhanceEngine()
  return engine.supported && !engine.broken
}

async function scrollToEnd(el: HTMLElement): Promise<HTMLElement> {
  const s = el.querySelector<HTMLElement>('.reader-surface')!
  await waitFor(() => expect(s.scrollHeight).toBeGreaterThan(s.clientHeight * 2))
  const atEnd = () => expect(s.scrollHeight - s.scrollTop - s.clientHeight).toBeLessThan(2)
  s.scrollTop = s.scrollHeight
  await waitFor(atEnd)
  const pages = [...el.querySelectorAll<HTMLImageElement>('img.reader-page')]
  await waitFor(() => {
    s.scrollTop = s.scrollHeight
    const top = s.getBoundingClientRect().top
    expect(pages.filter((p) => !p.complete && p.getBoundingClientRect().bottom >= top).length).toBe(0)
  })
  s.scrollTop = s.scrollHeight
  await waitFor(atEnd)
  return s
}

const loadedPage = (el: HTMLElement) => waitFor(() => {
  const p = el.querySelector<HTMLImageElement>('img.reader-page[data-loaded]')
  expect(p).not.toBeNull()
  return p!
})

export const Strip: Story = { play: async ({ canvas }) => { await seeRole(canvas, 'img', 'Chapter 40 - page 1') } }

export const UnloadedPagesBorrowTheLoadedShape: Story = {
  play: async ({ canvasElement: el }) => {
    const pages = () => [...el.querySelectorAll<HTMLImageElement>('img.reader-page')]
    await waitFor(() => expect(pages()[0]).toHaveAttribute('data-loaded'))
    await waitFor(() => expect(el.querySelector('.reader-continuous')).toHaveAttribute('data-shaped'))
    const last = pages().at(-1)!
    await expect(last).not.toHaveAttribute('data-loaded')
    await waitFor(() => expect(Math.abs(last.offsetHeight - pages()[0].offsetHeight)).toBeLessThan(pages()[0].offsetHeight * 0.02))
  },
}

export const WithGapBetweenPages: Story = { args: { gap: 24 } }
export const ResumesPartWayDown: Story = {
  args: { page: 6, seekVersion: 1 },
  play: async ({ canvas }) => { await expect(await canvas.findByRole('img', { name: 'Chapter 40 - page 7' })).toBeInTheDocument() },
}

export const ResumesPartWayDownATallSlice: Story = {
  args: { urls: Array.from({ length: 8 }, (_, i) => `/mock/strip/tall/${i + 1}.svg`), page: 4, seekVersion: 1, seekOffset: 0.5 },
  play: async ({ canvasElement: el }) => {
    const scroller = el.querySelector<HTMLElement>('.reader-surface')!
    const target = () => el.querySelectorAll<HTMLImageElement>('img.reader-page')[4]
    await waitFor(() => expect(target()).toHaveAttribute('data-loaded'))
    await waitFor(() => {
      const box = target().getBoundingClientRect()
      expect(Math.abs(scroller.getBoundingClientRect().top - box.top - box.height * 0.5)).toBeLessThan(4)
    })
  },
}

export const TouchPullAndRelease: Story = {
  play: async ({ canvas: c, canvasElement: el, args }) => {
    const s = await scrollToEnd(el)
    const touch = (y: number) => new Touch({ identifier: 1, target: s, clientX: 100, clientY: y })
    const send = (type: string, y?: number) => s.dispatchEvent(new TouchEvent(type, { touches: y == null ? [] : [touch(y)], changedTouches: [touch(y ?? 0)], bubbles: true }))
    const pull = Math.ceil(Math.max(140, s.clientHeight * 0.25))
    const start = s.clientHeight - 20

    send('touchstart', start); send('touchmove', start - pull / 2)
    await seeText(c, 'Pull up for next chapter')
    send('touchend')
    await waitFor(() => noText(c, 'Pull up for next chapter'))
    await expect(args.onPastEnd).not.toHaveBeenCalled()

    send('touchstart', start); send('touchmove', start - pull)
    await seeText(c, 'Release for next chapter')
    await expect(args.onPastEnd).not.toHaveBeenCalled()
    send('touchend')
    await calledTimes(args.onPastEnd, 1)
  },
}

export const WheelNudgeStaysQuiet: Story = {
  play: async ({ canvas: c, canvasElement: el }) => {
    const s = await scrollToEnd(el)
    wheel(s, 100); await wait(100)
    expect(c.queryByText('Scroll for next chapter')).toBeNull()

    wheel(s, 100)
    const card = await c.findByText('Scroll for next chapter')
    wheel(s, -100); await wait(100)
    expect(el.querySelector('.reader-next-chapter-hint')).toHaveAttribute('data-leaving')
    wheel(s, 200)
    await waitFor(() => expect(el.querySelector('.reader-next-chapter-hint')).not.toHaveAttribute('data-leaving'))
    expect(c.getByText('Scroll for next chapter')).toBe(card)

    wheel(s, -100)
    await waitFor(() => noText(c, 'Scroll for next chapter'))
  },
}

export const FullMeterHoldsWhileOpening: Story = {
  args: { onPastEnd: fn(() => true), nextLabel: 'Chapter 41' },
  play: async ({ canvas: c, canvasElement: el, args }) => {
    wheel(await scrollToEnd(el), 120, 25)
    await calledTimes(args.onPastEnd, 1)
    await seeText(c, 'Opening')
    const hint = el.querySelector('.reader-next-chapter-hint')!
    await waitFor(() => expect(hint).toHaveAttribute('data-state', 'ready'))
    await expect(hint).not.toHaveAttribute('data-leaving')
    await expect(args.onPastEnd).toHaveBeenCalledTimes(1)
  },
}

export const MeterHoldsWhenTheEndGrows: Story = {
  args: { onPastEnd: fn(() => true), nextLabel: 'Chapter 41' },
  play: async ({ canvasElement: el, args }) => {
    const s = await scrollToEnd(el)
    wheel(s, 120, 5)
    const hint = await waitFor(() => { const h = el.querySelector('.reader-next-chapter-hint'); expect(h).not.toBeNull(); return h! })
    ;[...el.querySelectorAll<HTMLImageElement>('img.reader-page')].at(-1)!.style.paddingBottom = '400px'
    wheel(s, 120); await wait(100)
    await expect(hint).not.toHaveAttribute('data-leaving')
    s.scrollTop = s.scrollHeight
    await waitFor(() => expect(s.scrollHeight - s.scrollTop - s.clientHeight).toBeLessThan(2))
    wheel(s, 120, 4)
    await calledTimes(args.onPastEnd, 1)
  },
}

export const LastChapter: Story = { args: { hasNext: false, page: 11, seekVersion: 1 } }
export const SepiaAndDimmed: Story = { args: { tone: toneFilter({ dim: 20, filter: 'sepia' }) } }
export const OriginalSize: Story = { args: { fit: 'original', scale: 100 } }

export const OriginalSizeAtTheSeriesWidth: Story = {
  args: { fit: 'original', scale: 150, pageWidth: 400, onPageWidth: fn() },
  play: async ({ canvasElement: el, args }) => {
    const page = await loadedPage(el)
    await waitFor(() => expect(Math.round(page.getBoundingClientRect().width)).toBe(600))
    await calledWith(args.onPageWidth, 800, expect.any(Number))
  },
}

export const FitHeightAtTheSeriesWidth: Story = {
  args: { fit: 'height', pageWidth: 400 },
  play: async ({ canvasElement: el }) => {
    const page = await loadedPage(el)
    await waitFor(() => expect(Math.round(page.getBoundingClientRect().width)).toBe(400))
  },
}

export const PageFailsToLoad: Story = {
  args: { urls: pageUrlsFor(4404, 4), label: 'Chapter 61' },
  parameters: { msw: [emptyApi('get', '/reader/chapter/4404/page/:n', 500)] },
  play: async ({ canvas: c }) => { await waitFor(() => expect(c.getAllByText('This page failed to load.').length).toBeGreaterThan(0)) },
}

export const Enhanced: Story = {
  args: { enhance: 'always', enhanceMethod: 'a4k-s' },
  play: async ({ args, canvas: c, canvasElement: el }) => {
    if (!(await engineWorks())) { await seeRole(c, 'img', 'Chapter 40 - page 1'); return }
    const orig = await waitFor(() => { const p = el.querySelector<HTMLImageElement>('img[data-page="0"]'); expect(p).toHaveAttribute('data-loaded'); return p! })
    const enhanced = await waitFor(() => { const cv = orig.nextElementSibling as HTMLCanvasElement | null; expect(cv?.dataset.enhanced).toBe('true'); return cv! }, { timeout: ENGINE_TIMEOUT })
    await expect(enhanced).toHaveAccessibleName('Chapter 40 - page 1')
    await waitFor(() => expect(orig).toHaveAttribute('aria-hidden', 'true'))
    await expect(orig).toBeVisible()
    const [a, b] = [orig.getBoundingClientRect(), enhanced.getBoundingClientRect()]
    await expect(Math.abs(a.top - b.top) + Math.abs(a.left - b.left) + Math.abs(a.width - b.width)).toBeLessThan(2)
    const range = (args.onEnhanceRange as Mock<(pages: number[], beyond: number, server: number[]) => void>).mock.lastCall?.[0] ?? []
    await expect(el.querySelectorAll('canvas.reader-enhanced').length).toBeLessThanOrEqual(range.length)

    compareKey('keydown')
    await waitFor(() => expect(enhanced).not.toBeVisible())
    await waitFor(() => expect(orig).not.toHaveAttribute('aria-hidden'))
    compareKey('keyup')
    await waitFor(() => expect(enhanced).toBeVisible())
    await waitFor(() => expect(orig).toHaveAttribute('aria-hidden', 'true'))
  },
}

export const EnhanceRangeRunsFarOnShortPages: Story = {
  args: { enhance: 'always', enhanceMethod: 'a4k-s', fit: 'original', scale: 25 },
  play: async ({ args }) => {
    const last = () => (args.onEnhanceRange as Mock<(pages: number[], beyond: number, server: number[]) => void>).mock.lastCall
    await waitFor(() => expect(last()?.[0]).toEqual(Array.from({ length: 12 }, (_, i) => i)))
    await waitFor(() => expect(last()?.[1]).toBeGreaterThan(0))
  },
}

export const EnhanceRangeStaysShortOnTallPages: Story = {
  args: { enhance: 'always', enhanceMethod: 'a4k-s', fit: 'original', scale: 400 },
  play: async ({ args }) => { await waitFor(() => expect(args.onEnhanceRange).toHaveBeenLastCalledWith([0, 1], 0, [0, 1])) },
}
