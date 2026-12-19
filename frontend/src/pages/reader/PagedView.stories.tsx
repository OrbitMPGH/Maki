import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, userEvent, waitFor } from 'storybook/test'
import { emptyApi, spreadImage } from '../../../.storybook/mocks/api'
import { pageUrlsFor } from '../../../.storybook/mocks/entry/fixtures'
import { calledWith, seeRole, seeText } from '../../../.storybook/storyHelpers'
import { toneFilter } from './prefs'
import PagedView from './PagedView'

const meta = {
  component: PagedView,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: { urls: pageUrlsFor(1132, 18), spread: [5], fit: 'height', direction: 'rtl', zoom: 1, scale: 100, label: 'Chapter 132', onMeasure: fn() },
  decorators: [(Story) => <div className="reader-root"><div className="reader-surface"><Story /></div></div>],
} satisfies Meta<typeof PagedView>

export default meta
type Story = StoryObj<typeof meta>

const ENGINE_TIMEOUT = 60_000
const spreads = Array.from({ length: 6 }, (_, i) => spreadImage(77, i + 1))
const spreadArgs = { urls: spreads, spread: [2], splitWide: 'split' as const, half: 0 as const, label: 'Chapter 7' }
const compareKey = (type: 'keydown' | 'keyup') => window.dispatchEvent(new KeyboardEvent(type, { key: 'h' }))

async function engineWorks(): Promise<boolean> {
  const { loadEnhanceEngine } = await import('../../lib/enhance')
  const engine = await loadEnhanceEngine()
  return engine.supported && !engine.broken
}

const waitEnhanced = (el: HTMLElement) => waitFor(() => {
  const c = el.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')
  expect(c?.dataset.enhanced).toBe('true')
  return c!
}, { timeout: ENGINE_TIMEOUT })

const softPage = `data:image/svg+xml,${encodeURIComponent(
  `<svg xmlns="http://www.w3.org/2000/svg" width="800" height="1200"><defs><filter id="soft"><feGaussianBlur stdDeviation="3"/></filter></defs><rect width="800" height="1200" fill="#fff"/><g filter="url(#soft)" stroke="#111" stroke-width="4" fill="none">${Array.from({ length: 24 }, (_, i) => `<path d="M0 ${i * 50} L800 ${i * 50 + 300}"/>`).join('')}${Array.from({ length: 16 }, (_, i) => `<circle cx="${(i % 4) * 200 + 100}" cy="${Math.floor(i / 4) * 300 + 150}" r="70"/>`).join('')}</g></svg>`,
)}`

export const SinglePage: Story = {
  play: async ({ args, canvas: c }) => { await seeRole(c, 'img', 'Chapter 132 - page 6'); await calledWith(args.onMeasure, 5, expect.anything()) },
}
export const FitWidth: Story = { args: { fit: 'width' } }
export const OriginalSizeScaledDown: Story = { args: { fit: 'original', scale: 60 } }

export const DoublePageRightToLeft: Story = {
  args: { spread: [3, 4] },
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 132 - page 4' })
    await seeRole(c, 'img', 'Chapter 132 - page 5')
    await expect([...el.querySelectorAll('img.reader-page')].map((i) => i.getAttribute('alt'))).toEqual(['Chapter 132 - page 5', 'Chapter 132 - page 4'])
  },
}

export const DoublePageLeftToRight: Story = {
  args: { spread: [3, 4], direction: 'ltr' },
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 132 - page 4' })
    await expect(el.querySelector('img.reader-page')?.getAttribute('alt')).toBe('Chapter 132 - page 4')
  },
}

export const ZoomedIn: Story = { args: { zoom: 2 } }
export const SepiaAndDimmed: Story = { args: { tone: toneFilter({ dim: 30, filter: 'sepia' }) } }

export const PageFailsToLoad: Story = {
  args: { urls: pageUrlsFor(4404, 10), spread: [0], label: 'Chapter 61' },
  parameters: { msw: [emptyApi('get', '/reader/chapter/4404/page/:n', 500)] },
  play: async ({ canvas: c }) => { await seeText(c, 'This page failed to load.'); await seeRole(c, 'button', 'Try again') },
}

export const SplitWidePageRightToLeft: Story = {
  args: spreadArgs,
  play: async ({ canvas: c, canvasElement: el }) => {
    const page = await c.findByRole('img', { name: 'Chapter 7 - page 3' })
    await waitFor(() => expect(page).toBeVisible())
    await waitFor(() => expect(page).toHaveClass('reader-region-image'))
    await expect(page.style.left).toBe('-100%')
    await expect(el.querySelector('canvas')?.width).toBe(800)
  },
}

export const SplitWidePageSecondHalf: Story = {
  args: { ...spreadArgs, half: 1 },
  play: async ({ canvas: c }) => { await expect((await c.findByRole('img', { name: 'Chapter 7 - page 3' })).style.left).toBe('0%') },
}

export const SplitWidePageLeftToRight: Story = {
  args: { ...spreadArgs, direction: 'ltr' },
  play: async ({ canvas: c }) => { await expect((await c.findByRole('img', { name: 'Chapter 7 - page 3' })).style.left).toBe('0%') },
}

export const RotatedWidePage: Story = {
  args: { ...spreadArgs, splitWide: 'rotate' },
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 7 - page 3' })
    const sizer = el.querySelector('canvas')
    await expect([sizer?.width, sizer?.height]).toEqual([1200, 1600])
    await expect(el.querySelector<HTMLElement>('.reader-region-frame')?.style.transform).toContain('rotate(-90deg)')
  },
}

export const SplitLeavesPortraitPagesWhole: Story = {
  args: { splitWide: 'split' },
  play: async ({ canvas: c, canvasElement: el }) => {
    await waitFor(() => expect(c.getByRole('img', { name: 'Chapter 132 - page 6' })).toHaveClass('reader-page'))
    await expect(el.querySelector('.reader-region')).toBeNull()
  },
}

export const CroppedBorders: Story = {
  args: { cropBorders: true },
  play: async ({ canvas: c, canvasElement: el }) => {
    await seeRole(c, 'img', 'Chapter 132 - page 6')
    const sizer = el.querySelector('canvas')
    await expect(sizer).not.toBeNull()
    await expect(sizer!.width).toBeLessThan(800)
    await expect(sizer!.height).toBeLessThan(1200)
  },
}

export const CroppedBordersAtOriginalSize: Story = { args: { cropBorders: true, fit: 'original' } }

export const CroppedDoublePage: Story = {
  args: { spread: [3, 4], cropBorders: true },
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 132 - page 4' })
    await c.findByRole('img', { name: 'Chapter 132 - page 5' })
    await waitFor(() => expect(el.querySelectorAll('.reader-region')).toHaveLength(2))
  },
}

export const Enhanced: Story = {
  args: { enhance: 'always', enhanceMethod: 'a4k-s' },
  play: async ({ canvas: c, canvasElement: el }) => {
    if (!(await engineWorks())) { await seeRole(c, 'img', 'Chapter 132 - page 6'); return }
    const enhanced = await waitEnhanced(el)
    const orig = el.querySelector<HTMLImageElement>('img.reader-region-image')!
    await waitFor(() => expect(c.getByRole('img', { name: 'Chapter 132 - page 6' })).toBe(enhanced))
    await waitFor(() => expect(orig).not.toBeVisible())
    await expect(enhanced.width).toBeGreaterThan(0)

    compareKey('keydown')
    await waitFor(() => expect(orig).toBeVisible())
    await expect(enhanced).not.toBeVisible()
    await expect(c.getByRole('img', { name: 'Chapter 132 - page 6' })).toBe(orig)
    compareKey('keyup')
    await waitFor(() => expect(enhanced).toBeVisible())
    await waitFor(() => expect(orig).not.toBeVisible())
  },
}

export const EnhancedSplitHalf: Story = {
  args: { ...spreadArgs, enhance: 'always', enhanceMethod: 'a4k-s' },
  play: async ({ canvasElement: el }) => {
    if (!(await engineWorks())) return
    await waitEnhanced(el)
    await expect(el.querySelector<HTMLElement>('img.reader-region-image')?.style.left).toBe('-100%')
  },
}

export const EnhanceAutoSoftPage: Story = {
  args: { urls: Array.from({ length: 18 }, () => softPage), enhance: 'auto', enhanceMethod: 'a4k-s' },
  play: async ({ canvasElement: el }) => { if (await engineWorks()) await waitEnhanced(el) },
}

export const EnhanceAutoAtSourceSize: Story = {
  args: { enhance: 'auto', enhanceMethod: 'a4k-s' },
  play: async ({ canvas: c, canvasElement: el }) => {
    if (!(await engineWorks())) return
    await waitFor(() => expect(el.querySelector('canvas.reader-enhanced')).not.toBeNull())
    await new Promise((r) => setTimeout(r, 500))
    await expect(el.querySelector<HTMLCanvasElement>('canvas.reader-enhanced')?.dataset.enhanced).toBe('false')
    await expect(c.getByRole('img', { name: 'Chapter 132 - page 6' })).toHaveClass('reader-region-image')
  },
}

export const CachedPageSkipsSkeletonLinger: Story = {
  args: { urls: [softPage], spread: [0], label: 'Chapter 132' },
  loaders: [async () => { const img = new Image(); img.src = softPage; await img.decode().catch(() => {}); return {} }],
  play: async ({ canvas: c, canvasElement: el }) => { await seeRole(c, 'img', 'Chapter 132 - page 1'); await expect(el.querySelector('.reader-page-skeleton')).toBeNull() },
}

function SpreadSwitchHarness(args: ComponentProps<typeof PagedView>) {
  const [spread, setSpread] = useState<number[]>(args.spread)
  return (<><button type="button" onClick={() => setSpread((s) => (s.length === 1 ? [3, 4] : [3]))}>Toggle spread</button><PagedView {...args} spread={spread} /></>)
}

export const SingleToDoubleResetsScroll: Story = {
  args: { fit: 'width', spread: [3] },
  render: (args) => <SpreadSwitchHarness {...args} />,
  play: async ({ canvas: c, canvasElement: el }) => {
    await c.findByRole('img', { name: 'Chapter 132 - page 4' })
    const s = el.querySelector<HTMLElement>('.reader-surface')!
    Object.assign(s.style, { overflow: 'auto', height: '300px' })
    s.scrollTop = 120
    await expect(s.scrollTop).toBeGreaterThan(0)
    await userEvent.click(c.getByRole('button', { name: 'Toggle spread' }))
    await c.findByRole('img', { name: 'Chapter 132 - page 5' })
    await waitFor(() => expect(s.scrollTop).toBe(0))
  },
}
