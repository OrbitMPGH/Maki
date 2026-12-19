import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { chapters, doublePrefs, makeManifest, mangaPrefs, readingProfiles, webtoonPrefs } from '../../../.storybook/mocks/entry/fixtures'
import { bodyOf, calledWith, clickBtn, clickText, phoneViewport, seeRole, seeText, type Scope } from '../../../.storybook/storyHelpers'
import ReaderToolbar from './ReaderToolbar'

function StatefulToolbar(props: ComponentProps<typeof ReaderToolbar>) {
  const [prefs, setPrefs] = useState(props.prefs)
  const [selection, setSelection] = useState(props.selection)
  const [incognito, setIncognito] = useState(props.incognito)
  return (
    <ReaderToolbar
      {...props}
      prefs={prefs} onPrefs={(p) => { props.onPrefs(p); setPrefs((c) => ({ ...c, ...p })) }}
      selection={selection} onSelection={(v) => { props.onSelection(v); setSelection(v) }}
      incognito={incognito} onIncognito={(v) => { props.onIncognito(v); setIncognito(v) }}
    />
  )
}

const meta = {
  component: ReaderToolbar,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    manifest: chapters[1132], page: 5, pageLabel: '6', onSeek: fn(), onPrevChapter: fn(), onNextChapter: fn(),
    prefs: mangaPrefs, onPrefs: fn(), selection: 'auto', onSelection: fn(), source: 'Profile', autoProfileId: 1,
    profiles: readingProfiles, fullscreen: false, onToggleFullscreen: fn(), zoom: 1, zoomMax: 4,
    onZoomIn: fn(), onZoomOut: fn(), onZoomReset: fn(), incognito: false, onIncognito: fn(), readingCounted: false,
    bookmarked: false, bookmarkDisabled: false, onToggleBookmark: fn(), noteCount: 3, notesOpen: false,
    onToggleNotes: fn(), stripOpen: false, onToggleStrip: fn(), visible: true, onHold: fn(), onReveal: fn(), onShortcuts: fn(),
  },
  render: (args) => <StatefulToolbar {...args} />,
  decorators: [(Story) => <div className="reader-root"><Story /></div>],
} satisfies Meta<typeof ReaderToolbar>

export default meta
type Story = StoryObj<typeof meta>

const PHONE_VIEWPORTS = {
  phone393: { name: 'Phone 393', styles: { width: '393px', height: '852px' }, type: 'mobile' },
  phone360: { name: 'Phone 360', styles: { width: '360px', height: '780px' }, type: 'mobile' },
} as const
const vp = (value: string, options?: typeof PHONE_VIEWPORTS) => ({
  parameters: { viewport: options ? { options } : { defaultViewport: value } },
  globals: { viewport: { value, isRotated: false } },
})

async function bottomBar(canvas: Scope) {
  const slider = await canvas.findByRole('slider', { name: 'Page' })
  const bar = slider.closest<HTMLElement>('.reader-bar-bottom')!
  const barBox = bar.getBoundingClientRect()
  for (const button of within(bar).getAllByRole('button')) {
    const b = button.getBoundingClientRect()
    await expect(b.left).toBeGreaterThanOrEqual(0); await expect(b.right).toBeLessThanOrEqual(window.innerWidth)
    await expect(b.top).toBeGreaterThanOrEqual(barBox.top); await expect(b.bottom).toBeLessThanOrEqual(barBox.bottom)
  }
  await waitFor(() => expect(getComputedStyle(bar).getPropertyValue('--reader-bottom-bar').trim()).toBe(`${Math.round(bar.offsetHeight)}px`))
  return { scrub: slider.closest<HTMLElement>('.reader-scrub')!.getBoundingClientRect(), bar, slider }
}

const scrubberFirst = async (bar: HTMLElement, slider: HTMLElement) =>
  expect(slider.compareDocumentPosition(within(bar).getAllByRole('button')[0]) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()

export const Default: Story = {
  play: async ({ args, canvas: c, userEvent: u }) => {
    await seeText(c, 'Lanterns Over Kasumi', '131 of 142 read, 150 in series')
    await clickBtn(c, u, 'Toggle bookmark'); await expect(args.onToggleBookmark).toHaveBeenCalledOnce()
    await clickBtn(c, u, 'Keyboard shortcuts'); await expect(args.onShortcuts).toHaveBeenCalledOnce()
  },
}

export const BookmarksOnTheSlider: Story = {
  args: { bookmarkedPages: new Set([3, 9]) },
  play: async ({ canvas: c }) => {
    await expect((await c.findByRole('slider', { name: 'Page' })).querySelectorAll('.reader-scrub-segment[data-bookmarked]')).toHaveLength(2)
    await expect(c.getByRole('link', { name: 'Back to series' })).toHaveAttribute('href', '/series/1')
  },
}

export const SettingsOpen: Story = {
  play: async ({ args, canvas: c, canvasElement: el, userEvent: u }) => {
    await clickBtn(c, u, 'Reader settings')
    const b = bodyOf(el)
    await seeRole(b, 'radiogroup', 'Layout')
    await clickText(b, u, 'Continuous'); await calledWith(args.onPrefs, { mode: 'vertical' })
    await clickBtn(b, u, 'Incognito'); await calledWith(args.onIncognito, true)
    await waitFor(() => expect(b.getByRole('button', { name: 'Incognito' })).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const FirstChapterOfSeries: Story = {
  args: { manifest: makeManifest({ ...chapters[1132], previousChapterId: null }), prefs: { ...mangaPrefs, direction: 'ltr' } },
  play: async ({ args, canvas: c, userEvent: u }) => {
    const prev = c.getByRole('button', { name: 'Previous chapter' })
    await waitFor(() => expect(prev).toHaveAttribute('aria-disabled', 'true'))
    await expect(c.getByRole('button', { name: 'Next chapter' })).not.toHaveAttribute('aria-disabled')
    await u.hover(prev); await expect(await bodyOf().findByRole('tooltip')).toHaveTextContent('Previous chapter')
    await u.click(prev); await expect(args.onPrevChapter).not.toHaveBeenCalled()
  },
}

export const LastChapterOnDisk: Story = {
  args: { manifest: chapters[1142], page: 11, pageLabel: '12' },
  play: async ({ canvas: c }) => { await waitFor(() => expect(c.getByRole('button', { name: 'Next chapter' })).toHaveAttribute('aria-disabled', 'true')) },
}

export const NextChapterFromTheToolbar: Story = {
  play: async ({ args, canvas: c, userEvent: u }) => { await clickBtn(c, u, 'Next chapter'); await expect(args.onNextChapter).toHaveBeenCalledOnce() },
}

export const EverythingRead: Story = {
  args: { manifest: chapters[2096], readingCounted: true, page: 23, pageLabel: '24' },
  play: async ({ canvas: c }) => { await expect((await c.findAllByText(/^all \d+ read/)).filter((el) => el.checkVisibility())).toHaveLength(1) },
}

export const Bookmarked: Story = { args: { bookmarked: true } }

export const BookmarksNeedConnection: Story = {
  args: { bookmarkDisabled: true },
  play: async ({ args, canvas: c, userEvent: u }) => {
    const bm = c.getByRole('button', { name: 'Toggle bookmark' })
    await waitFor(() => expect(bm).toHaveAttribute('aria-disabled', 'true'))
    await u.hover(bm); await expect(await bodyOf().findByRole('tooltip')).toHaveTextContent('Bookmarks need a connection')
    bm.focus(); await expect(bm).toHaveFocus()
    await u.click(bm); await u.keyboard('{Enter}'); await expect(args.onToggleBookmark).not.toHaveBeenCalled()
  },
}

export const Incognito: Story = { args: { incognito: true } }
export const ZoomedIn: Story = { args: { zoom: 2.5 }, play: async ({ args, canvas: c, userEvent: u }) => { await clickBtn(c, u, 'Reset zoom'); await expect(args.onZoomReset).toHaveBeenCalledOnce() } }
export const ThumbnailStripOpen: Story = { args: { stripOpen: true } }
export const ContinuousModeHidesZoom: Story = {
  args: { manifest: chapters[3040], prefs: webtoonPrefs, page: 12, pageLabel: '13', autoProfileId: 2 },
  play: async ({ canvas: c }) => { await expect(c.queryByRole('button', { name: 'Zoom in' })).not.toBeInTheDocument() },
}
export const DoublePageSpread: Story = { args: { manifest: chapters[1201], prefs: doublePrefs, page: 3, pageLabel: '4-5', selection: 'auto', source: 'Global' } }
export const Hidden: Story = { args: { visible: false } }

export const Mobile: Story = {
  ...vp('mobile2'),
  play: async ({ canvas: c }) => {
    const count = await seeText(c, '131/142 read')
    await expect(c.getByText('Series')).not.toBeVisible()
    await expect(count.scrollWidth).toBeLessThanOrEqual(count.clientWidth)
    await expect(count.getBoundingClientRect().bottom).toBeLessThanOrEqual(count.closest('.reader-bar-subtitle')!.getBoundingClientRect().bottom)
    await expect(count.getBoundingClientRect().right).toBeLessThanOrEqual(c.getByRole('button', { name: 'Notes (3)' }).getBoundingClientRect().left)
  },
}

export const CrowdedOnAPhone: Story = {
  ...phoneViewport,
  args: { prefs: { ...mangaPrefs, enhance: 'always' }, serverEnhancing: true, incognito: true },
  play: async ({ canvas: c }) => {
    const count = await c.findByText('131/142 read')
    const compare = await c.findByRole('button', { name: 'Hold to compare' })
    const sub = count.closest('.reader-bar-subtitle')!.getBoundingClientRect()
    await expect(count.getBoundingClientRect().top).toBeGreaterThanOrEqual(sub.bottom)
    await expect(sub.right).toBeLessThanOrEqual(compare.getBoundingClientRect().left)
  },
}

export const PhoneScrubberOnItsOwnRow: Story = {
  ...vp('phone393', PHONE_VIEWPORTS),
  play: async ({ canvas: c }) => {
    await expect(window.innerWidth).toBe(393)
    const { scrub, bar, slider } = await bottomBar(c)
    await expect(scrub.width).toBeGreaterThanOrEqual(window.innerWidth * 0.8)
    await scrubberFirst(bar, slider)
    const prev = within(bar).getAllByRole('button')[0].getBoundingClientRect()
    await expect(scrub.bottom).toBeLessThanOrEqual(prev.top)
    await expect(prev.bottom).toBeLessThanOrEqual(bar.getBoundingClientRect().bottom)
    await expect(scrub.top).toBeGreaterThanOrEqual(bar.getBoundingClientRect().top)
  },
}

export const PhoneScrubberAt320: Story = {
  ...phoneViewport,
  play: async ({ canvas: c }) => { await expect(window.innerWidth).toBeLessThanOrEqual(320); await expect((await bottomBar(c)).scrub.width).toBeGreaterThanOrEqual(window.innerWidth * 0.8) },
}

export const PhoneZoomedAt320: Story = {
  ...phoneViewport, args: { zoom: 2.5 },
  play: async ({ canvas: c }) => { await expect(window.innerWidth).toBeLessThanOrEqual(320); await c.findByRole('button', { name: 'Reset zoom' }); await bottomBar(c) },
}

export const PhoneAutoScrollRunning: Story = {
  ...vp('phone393', PHONE_VIEWPORTS),
  args: { prefs: webtoonPrefs, autoScroll: { on: true, level: 3, onToggle: fn(), onLevel: fn() } },
  play: async ({ canvas: c }) => {
    await expect(window.innerWidth).toBe(393); await c.findByRole('button', { name: 'Scroll faster' })
    const { bar, slider } = await bottomBar(c); await scrubberFirst(bar, slider)
  },
}

export const TabletScrubberInline: Story = {
  ...vp('tablet'),
  play: async ({ canvas: c }) => {
    await expect(window.innerWidth).toBeGreaterThan(576)
    const { scrub, bar } = await bottomBar(c)
    const prev = within(bar).getAllByRole('button')[0].getBoundingClientRect()
    await expect(scrub.left).toBeGreaterThan(prev.right - 1)
    await expect(Math.abs(scrub.top + scrub.height / 2 - (prev.top + prev.height / 2))).toBeLessThan(4)
  },
}
