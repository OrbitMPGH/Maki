import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { chapters, doublePrefs, makeManifest, mangaPrefs, readingProfiles, webtoonPrefs } from '../../../.storybook/mocks/entry/fixtures'
import ReaderToolbar from './ReaderToolbar'

type ToolbarProps = ComponentProps<typeof ReaderToolbar>

/** The groups the bars take, laid out flat so a story names only what it changes. */
interface FlatProps extends Pick<ToolbarProps, 'manifest' | 'prefs' | 'autoScroll' | 'visible' | 'onHold' | 'onReveal'> {
  page: number
  pageLabel: string
  bookmarkedPages?: ReadonlySet<number>
  readingCounted: boolean
  onSeek: (page: number) => void
  onPrevChapter: () => void
  onNextChapter: () => void
  onPrefs: ToolbarProps['settings']['onPrefs']
  selection: ToolbarProps['settings']['selection']
  onSelection: ToolbarProps['settings']['onSelection']
  source: ToolbarProps['settings']['source']
  autoProfileId: number | null
  profiles: ToolbarProps['settings']['profiles']
  incognito: boolean
  onIncognito: (value: boolean) => void
  zoom: number
  zoomMax: number
  onZoomIn: () => void
  onZoomOut: () => void
  onZoomReset: () => void
  bookmarked: boolean
  bookmarkDisabled: boolean
  onToggleBookmark: () => void
  noteCount: number
  notesOpen: boolean
  onToggleNotes: () => void
  serverEnhancing?: boolean
  stripOpen: boolean
  onToggleStrip: () => void
  fullscreen: boolean
  onToggleFullscreen: () => void
  onShortcuts: () => void
}

// The page owns the prefs, so a toggle has to land somewhere for the control to move.
function StatefulToolbar(props: FlatProps) {
  const [prefs, setPrefs] = useState(props.prefs)
  const [selection, setSelection] = useState(props.selection)
  const [incognito, setIncognito] = useState(props.incognito)
  return (
    <ReaderToolbar
      manifest={props.manifest}
      prefs={prefs}
      place={{
        page: props.page,
        pageLabel: props.pageLabel,
        bookmarkedPages: props.bookmarkedPages,
        readingCounted: props.readingCounted,
        hasPrevious: props.manifest.previousChapterId !== null,
        hasNext: props.manifest.nextChapterId !== null,
        onSeek: props.onSeek,
        onPrevChapter: props.onPrevChapter,
        onNextChapter: props.onNextChapter,
      }}
      zoom={{ level: props.zoom, max: props.zoomMax, onIn: props.onZoomIn, onOut: props.onZoomOut, onReset: props.onZoomReset }}
      bookmark={{ on: props.bookmarked, disabled: props.bookmarkDisabled, onToggle: props.onToggleBookmark }}
      notes={{ count: props.noteCount, open: props.notesOpen, onToggle: props.onToggleNotes }}
      enhance={{ server: props.serverEnhancing ?? false, phase: null }}
      autoScroll={props.autoScroll}
      settings={{
        onPrefs: (patch) => {
          props.onPrefs(patch)
          setPrefs((current) => ({ ...current, ...patch }))
        },
        autoLayout: false,
        selection,
        onSelection: (next) => {
          props.onSelection(next)
          setSelection(next)
        },
        source: props.source,
        autoProfileId: props.autoProfileId,
        profiles: props.profiles,
        incognito,
        onIncognito: (value) => {
          props.onIncognito(value)
          setIncognito(value)
        },
        hiddenCredits: null,
        onTapZonesShown: () => {},
      }}
      tools={{
        stripOpen: props.stripOpen,
        onToggleStrip: props.onToggleStrip,
        fullscreen: props.fullscreen,
        onToggleFullscreen: props.onToggleFullscreen,
        onShortcuts: props.onShortcuts,
      }}
      visible={props.visible}
      onHold={props.onHold}
      onReveal={props.onReveal}
    />
  )
}

const meta = {
  component: StatefulToolbar,
  tags: ['ai-generated'],
  parameters: { layout: 'fullscreen' },
  args: {
    manifest: chapters[1132],
    page: 5,
    pageLabel: '6',
    onSeek: fn(),
    onPrevChapter: fn(),
    onNextChapter: fn(),
    prefs: mangaPrefs,
    onPrefs: fn(),
    selection: 'auto',
    onSelection: fn(),
    source: 'Profile',
    autoProfileId: 1,
    profiles: readingProfiles,
    fullscreen: false,
    onToggleFullscreen: fn(),
    zoom: 1,
    zoomMax: 4,
    onZoomIn: fn(),
    onZoomOut: fn(),
    onZoomReset: fn(),
    incognito: false,
    onIncognito: fn(),
    readingCounted: false,
    bookmarked: false,
    bookmarkDisabled: false,
    onToggleBookmark: fn(),
    noteCount: 3,
    notesOpen: false,
    onToggleNotes: fn(),
    stripOpen: false,
    onToggleStrip: fn(),
    visible: true,
    onHold: fn(),
    onReveal: fn(),
    onShortcuts: fn(),
  },
  render: (args) => <StatefulToolbar {...args} />,
  decorators: [
    (Story) => (
      <div className="reader-root">
        <Story />
      </div>
    ),
  ],
} satisfies Meta<typeof StatefulToolbar>

export default meta
type Story = StoryObj<typeof meta>

export const Default: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await expect(await canvas.findByText('Lanterns Over Kasumi')).toBeVisible()
    await expect(await canvas.findByText('131 of 142 read, 150 in series')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Toggle bookmark' }))
    await expect(args.onToggleBookmark).toHaveBeenCalledOnce()
    await userEvent.click(await canvas.findByRole('button', { name: 'Keyboard shortcuts' }))
    await expect(args.onShortcuts).toHaveBeenCalledOnce()
  },
}

export const BookmarksOnTheSlider: Story = {
  args: { bookmarkedPages: new Set([3, 9]) },
  play: async ({ canvas }) => {
    const slider = await canvas.findByRole('slider', { name: 'Page' })
    await expect(slider.querySelectorAll('.reader-scrub-segment[data-bookmarked]')).toHaveLength(2)
    // Reached from nowhere in particular, back is the series page.
    await expect(canvas.getByRole('link', { name: 'Back to series' })).toHaveAttribute('href', '/series/1')
  },
}

export const SettingsOpen: Story = {
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Reader settings' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('radiogroup', { name: 'Layout' })).toBeVisible()
    await userEvent.click(await body.findByText('Continuous'))
    await waitFor(() => expect(args.onPrefs).toHaveBeenCalledWith({ mode: 'vertical' }))
    await userEvent.click(body.getByRole('button', { name: 'Incognito' }))
    await waitFor(() => expect(args.onIncognito).toHaveBeenCalledWith(true))
    // The toggle stays on after the click because the harness holds the state.
    await waitFor(() => expect(body.getByRole('button', { name: 'Incognito' })).toHaveAttribute('aria-pressed', 'true'))
  },
}

export const FirstChapterOfSeries: Story = {
  args: {
    manifest: makeManifest({ ...chapters[1132], previousChapterId: null }),
    prefs: { ...mangaPrefs, direction: 'ltr' },
  },
  play: async ({ args, canvas, userEvent }) => {
    const previous = canvas.getByRole('button', { name: 'Previous chapter' })
    await waitFor(() => expect(previous).toHaveAttribute('aria-disabled', 'true'))
    await expect(canvas.getByRole('button', { name: 'Next chapter' })).not.toHaveAttribute('aria-disabled')
    // Still hoverable, so its tooltip opens; a press does nothing.
    await userEvent.hover(previous)
    await expect(await within(document.body).findByRole('tooltip')).toHaveTextContent('Previous chapter')
    await userEvent.click(previous)
    await expect(args.onPrevChapter).not.toHaveBeenCalled()
  },
}

export const LastChapterOnDisk: Story = {
  args: { manifest: chapters[1142], page: 11, pageLabel: '12' },
  play: async ({ canvas }) => {
    // Right to left mirrors the chevrons, so the left one is the (missing) next chapter.
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Next chapter' })).toHaveAttribute('aria-disabled', 'true'))
  },
}

export const NextChapterFromTheToolbar: Story = {
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Next chapter' }))
    await expect(args.onNextChapter).toHaveBeenCalledOnce()
  },
}

export const EverythingRead: Story = {
  args: { manifest: chapters[2096], readingCounted: true, page: 23, pageLabel: '24' },
  play: async ({ canvas }) => {
    // The phone and wide readouts both say it; one shows at a time.
    const shown = (await canvas.findAllByText(/^all \d+ read/)).filter((el) => el.checkVisibility())
    await expect(shown).toHaveLength(1)
  },
}

export const Bookmarked: Story = {
  args: { bookmarked: true },
}

export const BookmarksNeedConnection: Story = {
  args: { bookmarkDisabled: true },
  play: async ({ args, canvas, userEvent }) => {
    const bookmark = canvas.getByRole('button', { name: 'Toggle bookmark' })
    await waitFor(() => expect(bookmark).toHaveAttribute('aria-disabled', 'true'))
    // The tooltip is the only place that says why, so hover and keyboard focus must still reach it.
    await userEvent.hover(bookmark)
    await expect(await within(document.body).findByRole('tooltip')).toHaveTextContent('Bookmarks need a connection')
    bookmark.focus()
    await expect(bookmark).toHaveFocus()
    await userEvent.click(bookmark)
    await userEvent.keyboard('{Enter}')
    await expect(args.onToggleBookmark).not.toHaveBeenCalled()
  },
}

export const Incognito: Story = {
  args: { incognito: true },
}

export const ZoomedIn: Story = {
  args: { zoom: 2.5 },
  play: async ({ args, canvas, userEvent }) => {
    await userEvent.click(await canvas.findByRole('button', { name: 'Reset zoom' }))
    await expect(args.onZoomReset).toHaveBeenCalledOnce()
  },
}

export const ThumbnailStripOpen: Story = {
  args: { stripOpen: true },
}

export const ContinuousModeHidesZoom: Story = {
  args: { manifest: chapters[3040], prefs: webtoonPrefs, page: 12, pageLabel: '13', autoProfileId: 2 },
  play: async ({ canvas }) => {
    await expect(canvas.queryByRole('button', { name: 'Zoom in' })).not.toBeInTheDocument()
  },
}

export const DoublePageSpread: Story = {
  args: { manifest: chapters[1201], prefs: doublePrefs, page: 3, pageLabel: '4-5', selection: 'auto', source: 'Global' },
}

export const Hidden: Story = {
  args: { visible: false },
}

export const Mobile: Story = {
  parameters: { viewport: { defaultViewport: 'mobile2' } },
  globals: { viewport: { value: 'mobile2', isRotated: false } },
  play: async ({ canvas }) => {
    // No room for the word "Series" beside a bare count; the count carries its own unit.
    const count = await canvas.findByText('131/142 read')
    await expect(count).toBeVisible()
    await expect(canvas.getByText('Series')).not.toBeVisible()
    // Whole, on the visible line, and clear of the notes button.
    await expect(count.scrollWidth).toBeLessThanOrEqual(count.clientWidth)
    await expect(count.getBoundingClientRect().bottom).toBeLessThanOrEqual(
      count.closest('.reader-bar-subtitle')!.getBoundingClientRect().bottom,
    )
    await expect(count.getBoundingClientRect().right).toBeLessThanOrEqual(
      canvas.getByRole('button', { name: 'Notes (3)' }).getBoundingClientRect().left,
    )
  },
}

// Compare, incognito and a note count on the narrowest phone: with no room for the whole count the
// series readout drops out of the line, rather than running under the buttons or being cut short.
export const CrowdedOnAPhone: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  args: { prefs: { ...mangaPrefs, enhance: 'always' }, serverEnhancing: true, incognito: true },
  play: async ({ canvas }) => {
    const count = await canvas.findByText('131/142 read')
    const compare = await canvas.findByRole('button', { name: 'Hold to compare' })
    const subtitle = count.closest('.reader-bar-subtitle')!
    await expect(count.getBoundingClientRect().top).toBeGreaterThanOrEqual(subtitle.getBoundingClientRect().bottom)
    await expect(subtitle.getBoundingClientRect().right).toBeLessThanOrEqual(compare.getBoundingClientRect().left)
  },
}

const PHONE_VIEWPORTS = {
  phone393: { name: 'Phone 393', styles: { width: '393px', height: '852px' }, type: 'mobile' },
  phone360: { name: 'Phone 360', styles: { width: '360px', height: '780px' }, type: 'mobile' },
} as const

/**
 * The bottom bar's buttons, every one inside the bar and the screen, and the scrubber's box. What
 * sits above the bar clears it by --reader-bottom-bar, so that has to match the bar's height.
 */
async function bottomBar(canvas: { findByRole: (role: string, options: { name: string }) => Promise<HTMLElement> }) {
  const slider = await canvas.findByRole('slider', { name: 'Page' })
  const bar = slider.closest<HTMLElement>('.reader-bar-bottom')!
  const barBox = bar.getBoundingClientRect()
  const buttons = within(bar).getAllByRole('button')
  for (const button of buttons) {
    const box = button.getBoundingClientRect()
    await expect(box.left).toBeGreaterThanOrEqual(0)
    await expect(box.right).toBeLessThanOrEqual(window.innerWidth)
    await expect(box.top).toBeGreaterThanOrEqual(barBox.top)
    await expect(box.bottom).toBeLessThanOrEqual(barBox.bottom)
  }
  await waitFor(() =>
    expect(getComputedStyle(bar).getPropertyValue('--reader-bottom-bar').trim()).toBe(`${Math.round(bar.offsetHeight)}px`),
  )
  return { scrub: slider.closest<HTMLElement>('.reader-scrub')!.getBoundingClientRect(), bar, slider }
}

/** On a phone the scrubber comes first in Tab order, as it is the row on top. */
async function scrubberFirst(bar: HTMLElement, slider: HTMLElement) {
  const first = within(bar).getAllByRole('button')[0]
  await expect(slider.compareDocumentPosition(first) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
}

/**
 * On a phone the scrubber takes a full-width row of its own above the tools; beside seven buttons
 * it was left about 80px at 393px.
 */
export const PhoneScrubberOnItsOwnRow: Story = {
  parameters: { viewport: { options: PHONE_VIEWPORTS } },
  globals: { viewport: { value: 'phone393', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBe(393)
    const { scrub, bar, slider } = await bottomBar(canvas)
    await expect(scrub.width).toBeGreaterThanOrEqual(window.innerWidth * 0.8)
    await scrubberFirst(bar, slider)
    // The first button is the chapter arrow that used to sit beside the scrubber.
    const previous = within(bar).getAllByRole('button')[0].getBoundingClientRect()
    await expect(scrub.bottom).toBeLessThanOrEqual(previous.top)
    // Both rows sit inside the bar.
    await expect(previous.bottom).toBeLessThanOrEqual(bar.getBoundingClientRect().bottom)
    await expect(scrub.top).toBeGreaterThanOrEqual(bar.getBoundingClientRect().top)
  },
}

/** The narrowest phones keep every tool on the second row inside the screen. */
export const PhoneScrubberAt320: Story = {
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBeLessThanOrEqual(320)
    const { scrub } = await bottomBar(canvas)
    await expect(scrub.width).toBeGreaterThanOrEqual(window.innerWidth * 0.8)
  },
}

/** Zoomed in at 320px, Reset zoom joins the row and the tools wrap; the bar grows to hold them. */
export const PhoneZoomedAt320: Story = {
  args: { zoom: 2.5 },
  parameters: { viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBeLessThanOrEqual(320)
    await canvas.findByRole('button', { name: 'Reset zoom' })
    await bottomBar(canvas)
  },
}

/** Continuous mode with auto-scroll running adds its speed controls to the tools row. */
export const PhoneAutoScrollRunning: Story = {
  args: {
    prefs: webtoonPrefs,
    autoScroll: { on: true, level: 3, onToggle: fn(), onLevel: fn() },
  },
  parameters: { viewport: { options: PHONE_VIEWPORTS } },
  globals: { viewport: { value: 'phone393', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBe(393)
    await canvas.findByRole('button', { name: 'Scroll faster' })
    const { bar, slider } = await bottomBar(canvas)
    await scrubberFirst(bar, slider)
  },
}

/** Tablets and up keep one row, the scrubber between the chapter buttons. */
export const TabletScrubberInline: Story = {
  parameters: { viewport: { defaultViewport: 'tablet' } },
  globals: { viewport: { value: 'tablet', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBeGreaterThan(576)
    const { scrub, bar } = await bottomBar(canvas)
    const previous = within(bar).getAllByRole('button')[0].getBoundingClientRect()
    await expect(scrub.left).toBeGreaterThan(previous.right - 1)
    await expect(Math.abs(scrub.top + scrub.height / 2 - (previous.top + previous.height / 2))).toBeLessThan(4)
  },
}
