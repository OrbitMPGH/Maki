import { useState, type ComponentProps } from 'react'
import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, fn, waitFor, within } from 'storybook/test'
import { chapters, doublePrefs, makeManifest, mangaPrefs, readingProfiles, webtoonPrefs } from '../../../.storybook/mocks/entry/fixtures'
import { i18n } from '../../i18n'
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
  onOpenChapter: ToolbarProps['tools']['onOpenChapter']
  pairShift?: ToolbarProps['place']['pairShift']
  hiddenCredits?: ToolbarProps['settings']['hiddenCredits']
  fullscreen: boolean
  onToggleFullscreen: () => void
  onShortcuts: () => void
}

// The page owns the prefs, so a toggle has to land somewhere for the control to move.
function StatefulToolbar(props: FlatProps) {
  const [prefs, setPrefs] = useState(props.prefs)
  const [selection, setSelection] = useState(props.selection)
  const [incognito, setIncognito] = useState(props.incognito)
  const [chaptersOpen, setChaptersOpen] = useState(false)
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
        previousNumber: props.manifest.previousChapterNumber,
        nextNumber: props.manifest.nextChapterNumber,
        pairShift: props.pairShift,
        onSeek: props.onSeek,
        onPrevChapter: props.onPrevChapter,
        onNextChapter: props.onNextChapter,
      }}
      zoom={{ level: props.zoom, max: props.zoomMax, onIn: props.onZoomIn, onOut: props.onZoomOut, onReset: props.onZoomReset }}
      bookmark={{ on: props.bookmarked, disabled: props.bookmarkDisabled, offline: props.bookmarkDisabled, onToggle: props.onToggleBookmark }}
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
        hiddenCredits: props.hiddenCredits ?? null,
        onTapZonesShown: () => {},
      }}
      tools={{
        chaptersOpen,
        onChapters: setChaptersOpen,
        onOpenChapter: props.onOpenChapter,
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
    onOpenChapter: fn(),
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
    await expect(await canvas.findByText(/^all \d+ read/)).toBeVisible()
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

const PHONE_VIEWPORTS = {
  phone393: { name: 'Phone 393', styles: { width: '393px', height: '852px' }, type: 'mobile' },
  phone390: { name: 'Phone 390', styles: { width: '390px', height: '844px' }, type: 'mobile' },
  phone320: { name: 'Phone 320', styles: { width: '320px', height: '568px' }, type: 'mobile' },
  sideways: { name: 'Phone on its side', styles: { width: '740px', height: '360px' }, type: 'mobile' },
} as const

const on = (viewport: keyof typeof PHONE_VIEWPORTS, locale = 'en') => ({
  parameters: { viewport: { options: PHONE_VIEWPORTS } },
  globals: { viewport: { value: viewport, isRotated: false }, locale },
})

type Canvas = Parameters<NonNullable<Story['play']>>[0]['canvas']

/**
 * The bottom bar's buttons, every one inside the bar and the screen, and the scrubber's box. What
 * sits above the bar clears it by --reader-bottom-bar, so that has to match the bar's height.
 */
async function bottomBar(canvas: Canvas) {
  const slider = (await canvas.findAllByRole('slider'))[0]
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

/** Five tools, a fifth of the screen each and as tall as a finger, with a name that is whole. */
async function fiveTools(bar: HTMLElement) {
  const tools = [...bar.querySelectorAll<HTMLElement>('.reader-tool')]
  await expect(tools).toHaveLength(5)
  for (const tool of tools) {
    const box = tool.getBoundingClientRect()
    await expect(box.height).toBeGreaterThanOrEqual(48)
    await expect(Math.abs(box.width - tools[0].getBoundingClientRect().width)).toBeLessThan(1)
    const name = tool.querySelector<HTMLElement>('.reader-tool-name')!
    await waitFor(() => expect(name.scrollWidth).toBeLessThanOrEqual(name.clientWidth))
    await expect(name.scrollHeight).toBeLessThanOrEqual(name.clientHeight + 1)
    await expect(parseFloat(getComputedStyle(name).fontSize)).toBeGreaterThanOrEqual(9.9)
  }
  return tools
}

const paced = { chapterSeconds: 300, style: 'paged', totalChapters: 150 } as const

/** The top bar only says where you are; the chapters around this one stand at the ends of the page bar. */
export const Phone: Story = {
  ...on('phone390'),
  args: { manifest: { ...chapters[1132], title: 'A lamp in the rain', readingPace: paced } },
  play: async ({ args, canvas, canvasElement, userEvent }) => {
    const top = canvasElement.querySelector<HTMLElement>('.reader-bar-top')!
    await expect(await canvas.findByText('A lamp in the rain')).toBeVisible()
    await expect(within(top).getAllByRole('button')).toHaveLength(1)
    const { scrub, bar } = await bottomBar(canvas)
    await expect(scrub.width).toBeGreaterThanOrEqual(window.innerWidth * 0.55)
    await expect(within(bar).getByText('6 / 18')).toBeVisible()
    await expect(within(bar).getByText(/ left$/)).toBeVisible()
    await fiveTools(bar)
    // Right to left, the next chapter lies on the left.
    const next = within(bar).getByRole('button', { name: /^Next chapter\s*133$/ })
    const previous = within(bar).getByRole('button', { name: /^Previous chapter\s*131$/ })
    await expect(next.getBoundingClientRect().right).toBeLessThanOrEqual(scrub.left)
    await expect(previous.getBoundingClientRect().left).toBeGreaterThanOrEqual(scrub.right)
    await userEvent.click(next)
    await expect(args.onNextChapter).toHaveBeenCalledOnce()
    await userEvent.click(within(bar).getByRole('button', { name: 'Notes (3)' }))
    await expect(args.onToggleNotes).toHaveBeenCalledOnce()
  },
}

export const PhoneLeftToRight: Story = {
  ...on('phone390'),
  args: { prefs: { ...mangaPrefs, direction: 'ltr' } },
  play: async ({ canvas }) => {
    const { scrub, bar } = await bottomBar(canvas)
    await expect(within(bar).getByRole('button', { name: /^Next chapter/ }).getBoundingClientRect().left).toBeGreaterThanOrEqual(scrub.right)
  },
}

export const PhoneBookmarked: Story = {
  ...on('phone390'),
  args: { bookmarked: true, bookmarkedPages: new Set([5]) },
  play: async ({ args, canvas, userEvent }) => {
    const bookmark = await canvas.findByRole('button', { name: 'Bookmark' })
    await expect(bookmark).toHaveAttribute('aria-pressed', 'true')
    await userEvent.click(bookmark)
    await expect(args.onToggleBookmark).toHaveBeenCalledOnce()
  },
}

/** Without a next chapter its end of the page bar stays empty. */
export const PhoneWithoutNextChapter: Story = {
  ...on('phone390'),
  args: { manifest: chapters[1142], page: 11, pageLabel: '12' },
  play: async ({ canvas }) => {
    const { scrub, bar } = await bottomBar(canvas)
    await expect(within(bar).queryByRole('button', { name: /^Next chapter/ })).toBeNull()
    await expect(within(bar).getByRole('button', { name: /^Previous chapter/ })).toBeVisible()
    await expect(scrub.left).toBeGreaterThan(40)
  },
}

export const PhoneSideways: Story = {
  ...on('sideways'),
  play: async ({ canvas }) => {
    const { bar } = await bottomBar(canvas)
    await expect(bar.offsetHeight).toBeLessThan(window.innerHeight / 3)
  },
}

/** Compare, incognito, a note count and a long title on the narrowest phone. */
export const PhoneCrowded: Story = {
  ...on('phone320'),
  args: {
    manifest: { ...chapters[1132], title: 'The night the harbour lamps went out one after the other' },
    prefs: { ...mangaPrefs, enhance: 'always' },
    serverEnhancing: true,
    incognito: true,
    zoom: 2.5,
  },
  play: async ({ canvas }) => {
    const { bar } = await bottomBar(canvas)
    await fiveTools(bar)
    await expect(canvas.getByText('Chapter 132').getBoundingClientRect().right).toBeLessThanOrEqual(320)
  },
}

/** "Bookmark" and "View" by their message ids, in the words a catalogue may not have yet. */
const names = (locale: string, bookmark: string, view: string): Story => ({
  ...on('phone320', locale),
  loaders: [
    async () => {
      i18n.load(locale, { PZlHt8: [bookmark], LsvJDO: [view] })
      return {}
    },
  ],
  play: async ({ canvas }) => {
    const { bar } = await bottomBar(canvas)
    await expect(within(bar).getByText(bookmark)).toBeVisible()
    await expect(within(bar).getByText(view)).toBeVisible()
    await fiveTools(bar)
  },
})

export const NamesAt320InGerman: Story = names('de', 'Lesezeichen', 'Ansicht')
export const NamesAt320InSpanish: Story = names('es', 'Marcadores', 'Vista')
export const NamesAt320InRussian: Story = names('ru', 'Закладка', 'Вид')
export const NamesAt320InPolish: Story = names('pl', 'Zakładka', 'Widok')
export const NamesAt320InJapanese: Story = names('ja', 'しおり', '表示')

type PlayArgs = Parameters<NonNullable<Story['play']>>[0]

async function openView({ canvas, canvasElement, userEvent }: Pick<PlayArgs, 'canvas' | 'canvasElement' | 'userEvent'>) {
  await userEvent.click(await canvas.findByRole('button', { name: 'View' }))
  const sheet = await within(canvasElement.ownerDocument.body).findByRole('dialog', { name: 'View' })
  await waitFor(() => expect(within(sheet).getByRole('radiogroup', { name: 'Layout' })).toBeVisible())
  return within(sheet)
}

export const ViewInSingle: Story = {
  ...on('phone390'),
  play: async (context) => {
    const { args, userEvent } = context
    const sheet = await openView(context)
    await userEvent.click(sheet.getByRole('button', { name: 'Zoom in' }))
    await expect(args.onZoomIn).toHaveBeenCalledOnce()
    await expect(sheet.getByRole('button', { name: 'Zoom out' })).toHaveAttribute('aria-disabled', 'true')
    await expect(sheet.queryByRole('button', { name: 'Scroll faster' })).toBeNull()
    await expect(sheet.queryByRole('button', { name: /^Hold to compare/ })).toBeNull()
    await userEvent.click(sheet.getByRole('button', { name: /^Page look/ }))
    await userEvent.click(await sheet.findByRole('button', { name: /^Back/ }))
    await expect(await sheet.findByRole('radiogroup', { name: 'Layout' })).toBeVisible()
  },
}

export const ViewInDouble: Story = {
  ...on('phone390'),
  args: { manifest: chapters[1201], prefs: doublePrefs, page: 3, pageLabel: '4-5', source: 'Global', pairShift: { on: false, onToggle: fn() } },
  play: async (context) => {
    const sheet = await openView(context)
    await context.userEvent.click(sheet.getByRole('switch', { name: /^Shift page pairs by one/ }))
    await expect(context.args.pairShift?.onToggle).toHaveBeenCalledOnce()
  },
}

/** Start leaves the page to the strip: the sheet closes with it. */
export const ViewInContinuous: Story = {
  ...on('phone390'),
  args: {
    manifest: chapters[3040],
    prefs: webtoonPrefs,
    page: 12,
    pageLabel: '13',
    autoProfileId: 2,
    autoScroll: { on: false, level: 3, onToggle: fn(), onLevel: fn() },
  },
  play: async (context) => {
    const { args, canvasElement, userEvent } = context
    const sheet = await openView(context)
    await expect(sheet.queryByRole('button', { name: 'Zoom in' })).toBeNull()
    await userEvent.click(sheet.getByRole('button', { name: 'Scroll faster' }))
    await expect(args.autoScroll?.onLevel).toHaveBeenCalledWith(4)
    await userEvent.click(sheet.getByRole('button', { name: 'Start' }))
    await expect(args.autoScroll?.onToggle).toHaveBeenCalledOnce()
    await waitFor(() => expect(within(canvasElement.ownerDocument.body).queryByRole('dialog', { name: 'View' })).toBeNull())
  },
}

export const ViewWithEnhance: Story = {
  ...on('phone390'),
  args: { prefs: { ...mangaPrefs, enhance: 'always', hideCredits: true }, serverEnhancing: true, hiddenCredits: { count: 2, cut: false, onShow: fn() } },
  play: async (context) => {
    const sheet = await openView(context)
    await expect(sheet.getByRole('button', { name: /^Hold to compare/ })).toBeVisible()
    await context.userEvent.click(sheet.getByRole('button', { name: /^Chapters/ }))
    await context.userEvent.click(await sheet.findByRole('button', { name: 'Show' }))
    await expect(context.args.hiddenCredits?.onShow).toHaveBeenCalledOnce()
  },
}

/** Tablets and up keep one row, the scrubber between the chapter buttons. */
export const TabletScrubberInline: Story = {
  parameters: { viewport: { defaultViewport: 'tablet' } },
  globals: { viewport: { value: 'tablet', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(window.innerWidth).toBeGreaterThan(767)
    const { scrub, bar } = await bottomBar(canvas)
    const previous = within(bar).getAllByRole('button')[0].getBoundingClientRect()
    await expect(scrub.left).toBeGreaterThan(previous.right - 1)
    await expect(Math.abs(scrub.top + scrub.height / 2 - (previous.top + previous.height / 2))).toBeLessThan(4)
  },
}
