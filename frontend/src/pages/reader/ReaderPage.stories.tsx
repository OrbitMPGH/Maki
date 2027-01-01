import type { Meta, StoryObj } from '@storybook/react-vite'
import { expect, waitFor, within } from 'storybook/test'
import { http, HttpResponse } from 'msw'
import { useLocation } from 'react-router-dom'
import { api, failWith, neverResolve } from '../../../.storybook/mocks/api'
import { chapters } from '../../../.storybook/mocks/entry/fixtures'
import type { ReaderManifest } from '../../api/reader'
import ReaderPage from './ReaderPage'
import { setProgressDebounceForTest } from './useReaderProgress'

const meta = {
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

/** The chapter request fails once, then hangs, so Try again stays in its loading state. Reset per story. */
let chapterRequests = 0
const failOnceThenHang = (fail: () => Response) =>
  http.get(api('/reader/chapter/:id'), () => (chapterRequests++ === 0 ? fail() : neverResolve()))
const resetChapterRequests = () => {
  chapterRequests = 0
}

type PlayArgs = Parameters<NonNullable<Story['play']>>[0]

/** A tap in the middle of the page is what summons the toolbars. */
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

/** Resumes on page 6 of 18 and shows it: the page has to be in before anything else is true. */
export const PagedManga: Story = {
  parameters: open(1132),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
    await expect(await canvas.findByText('Page 6 of 18')).toBeInTheDocument()
  },
}

export const ToolbarOpen: Story = {
  parameters: open(1132),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await summonChrome({ canvasElement, userEvent })
    await expect(await canvas.findByRole('link', { name: 'Back to series' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Toggle bookmark' })).toBeVisible()
    await expect(await canvas.findByText('6 / 18')).toBeVisible()
  },
}

export const SettingsOpen: Story = {
  parameters: open(1132),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Reader settings' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('button', { name: /^Reading profile: / })).toBeVisible()
    await waitFor(() =>
      expect(canvasElement.ownerDocument.querySelector('.reader-settings-scope')).toHaveTextContent(/profile and every series using it/),
    )
  },
}

export const ChangingLayoutInSettings: Story = {
  parameters: open(1132),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Reader settings' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.click(await body.findByText('Continuous'))
    // Continuous mode lays every page out, so a page far from the resume point is in the document.
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 18' }, { timeout: 5000 })).toBeInTheDocument()
  },
}

export const ThumbnailStrip: Story = {
  parameters: open(1132),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await userEvent.keyboard('t')
    // Bookmarks come from the server; page 4 is one of the two in the fixture.
    await expect(await canvas.findByRole('button', { name: 'Go to page 4 (bookmarked)' })).toBeInTheDocument()
    await waitFor(() => expect(canvas.getByRole('button', { name: 'Go to page 6' })).toHaveAttribute('aria-current', 'true'))
  },
}

export const NoteMarkersOnThumbnails: Story = {
  parameters: open(1132),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await userEvent.keyboard('t')
    await expect(await canvas.findByRole('button', { name: 'Go to page 2 (has notes)' })).toHaveAttribute('data-noted', 'true')
    await expect(await canvas.findByRole('button', { name: 'Go to page 12 (has notes)' })).toBeInTheDocument()
  },
}

export const NotesPanelOpens: Story = {
  parameters: open(1132),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Notes (3)' }))
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: 'Notes, Chapter 132' })).toBeVisible()
    await expect(await body.findByText(/tea cups/)).toBeVisible()
    // Escape closes the panel and leaves the reader where it is.
    await userEvent.keyboard('{Escape}')
    await waitFor(() => expect(body.queryByRole('dialog', { name: 'Notes, Chapter 132' })).toBeNull())
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
  },
}

export const NotesPanelKeepsPageKeys: Story = {
  parameters: open(1132),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Notes (3)' }))
    const body = within(canvasElement.ownerDocument.body)
    await userEvent.type(await body.findByRole('textbox', { name: 'Write a note' }), 'Typing {ArrowLeft}b t')
    // Keys typed into the box never reach the page behind it.
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
  },
}

export const NotesFromAnInboxLink: Story = {
  parameters: { router: { path: '/read/:chapterId', initialEntries: ['/read/1132?notes=3'] } },
  play: async ({ canvasElement }) => {
    const body = within(canvasElement.ownerDocument.body)
    await expect(await body.findByRole('dialog', { name: 'Notes, Chapter 132' })).toBeVisible()
    await waitFor(() => expect(canvasElement.ownerDocument.getElementById('note-thread-3')).toHaveAttribute('data-highlight'))
  },
}
export const KeyboardShortcuts: Story = {
  parameters: open(1132),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await userEvent.keyboard('?')
    const dialog = await canvas.findByRole('dialog', { name: 'Keyboard shortcuts' })
    await waitFor(() => expect(dialog).toBeVisible())
    await userEvent.keyboard('{Escape}')
    await expect(canvas.queryByRole('dialog')).not.toBeInTheDocument()
  },
}

export const PagingForward: Story = {
  parameters: open(1132),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    // The default direction is right to left, so the left arrow is "next".
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 7' })).toBeVisible()
  },
}

function LocationProbe() {
  const location = useLocation()
  return <output data-testid="location">{location.pathname + location.search}</output>
}

const peekWrites: { pageIndex: number }[] = []

/**
 * A Last pages tile opens its page, not the saved one (page 6), and drops `?page=` from the address.
 * Looking writes nothing, not even the reading time banked by the time you leave; the first page
 * turn does. The page is made to count as focused so the clock runs, as it would in the app.
 */
export const OpensAtAnAskedPageWithoutSaving: Story = {
  parameters: {
    router: { path: '/read/:chapterId', initialEntries: ['/read/7801?page=3'] },
    msw: [
      withManifest({ ...chapters[1132], chapterId: 7801 }),
      http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
        // A story before this one can still be flushing its own chapter as it unmounts.
        if (params.id === '7801') peekWrites.push((await request.json()) as { pageIndex: number })
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  },
  decorators: [
    (Story) => (
      <>
        <Story />
        <LocationProbe />
      </>
    ),
  ],
  beforeEach: () => {
    peekWrites.length = 0
    setProgressDebounceForTest(100, 100)
    const hasFocus = document.hasFocus
    document.hasFocus = () => true
    return () => {
      document.hasFocus = hasFocus
      setProgressDebounceForTest(null, null)
    }
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 3' })).toBeVisible()
    await waitFor(() => expect(canvas.getByTestId('location')).toHaveTextContent(/^\/read\/7801$/))
    // Over a second of reading time banked, which the final flush would otherwise carry.
    await new Promise((resolve) => setTimeout(resolve, 1300))
    window.dispatchEvent(new PageTransitionEvent('pagehide'))
    await new Promise((resolve) => setTimeout(resolve, 200))
    await expect(peekWrites).toHaveLength(0)
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 4' })).toBeVisible()
    await waitFor(() => expect(peekWrites.some((write) => write.pageIndex === 3)).toBe(true))
  },
}

export const ContinuousWebtoon: Story = {
  parameters: open(3040),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })).toBeVisible()
  },
}

/** The bottom of the screen moves the strip down most of a screen, Shift + Space brings it back. */
export const ContinuousTapMovesAScreen: Story = {
  parameters: open(3040),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(surface.scrollHeight).toBeGreaterThan(surface.clientHeight * 2))
    const start = surface.scrollTop
    const box = surface.getBoundingClientRect()
    await userEvent.pointer({
      keys: '[MouseLeft]',
      target: surface,
      coords: { clientX: box.left + box.width / 2, clientY: box.top + box.height * 0.9 },
    })
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(start + surface.clientHeight * 0.8))
    await expect(canvasElement.querySelector('.reader-bar-bottom')).toHaveAttribute('data-visible', 'false')
    await userEvent.keyboard('{Shift>} {/Shift}')
    await waitFor(() => expect(Math.abs(surface.scrollTop - start)).toBeLessThan(4))
  },
}

export const ContinuousAutoScroll: Story = {
  parameters: open(3040),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(surface.scrollHeight).toBeGreaterThan(surface.clientHeight * 2))
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Auto-scroll' }))
    const start = surface.scrollTop
    await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(start + 20))
  },
}

// Chapter ids of their own: with isolate off, page URLs of a chapter other stories open are already
// in the image cache as portrait pages, and these handlers would never be asked.
const stripPages = (chapterId: number) =>
  http.get(api(`/reader/chapter/${chapterId}/page/:n`), ({ params }) =>
    HttpResponse.redirect(`/mock/strip/${chapterId}/${Number(params.n) + 1}.svg`),
  )
const spreadPages = (chapterId: number) =>
  http.get(api(`/reader/chapter/${chapterId}/page/:n`), ({ params }) =>
    HttpResponse.redirect(`/mock/spread/${chapterId}/${Number(params.n) + 1}.svg`),
  )

/** Paged by default, but every page is a tall strip slice, so the chapter opens scrolling. */
export const WebtoonChapterOpensContinuous: Story = {
  parameters: {
    ...open(7701),
    msw: [
      withManifest({
        ...chapters[1132],
        chapterId: 7701,
        prefsSource: 'Global',
        prefs: { ...chapters[1132].prefs, autoWebtoon: true },
      }),
      stripPages(7701),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() => expect(canvasElement.querySelector('.reader-continuous')).not.toBeNull())
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: 'Reader settings' }))
    const popover = within(canvasElement.ownerDocument.body)
    await expect(await popover.findByText("Continuous, because this chapter's pages are very tall.")).toBeVisible()
  },
}

/** A profile's layout is a choice, so tall pages leave it alone. */
export const ProfileLayoutBeatsWebtoonDetection: Story = {
  parameters: { ...open(7702), msw: [withManifest({ ...chapters[1132], chapterId: 7702 }), stripPages(7702)] },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await expect(canvasElement.querySelector('.reader-continuous')).toBeNull()
  },
}

/** Each half of a spread is a turn of its own, but both are page 6 as far as progress goes. */
export const SplitSpreadRightToLeft: Story = {
  parameters: {
    ...open(7703),
    msw: [
      withManifest({ ...chapters[1132], chapterId: 7703, prefs: { ...chapters[1132].prefs, splitWide: 'split' } }),
      spreadPages(7703),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    const first = await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await expect(first.style.left).toBe('-100%')
    await userEvent.keyboard('{ArrowLeft}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).style.left).toBe('0%')
    await expect(await canvas.findByText('Page 6 of 18')).toBeInTheDocument()
    await userEvent.keyboard('{ArrowLeft}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 7' })).style.left).toBe('-100%')
    // Back again lands on the half read last.
    await userEvent.keyboard('{ArrowRight}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).style.left).toBe('0%')
  },
}

const seriesPrefsSaves: ReaderManifest['prefs'][] = []

/** Picking a layout over a detected webtoon is kept for the series with detection off, so it sticks. */
export const HandPickedLayoutStaysWithTheSeries: Story = {
  parameters: {
    ...open(7704),
    msw: [
      withManifest({
        ...chapters[1132],
        chapterId: 7704,
        prefsSource: 'Global',
        prefs: { ...chapters[1132].prefs, autoWebtoon: true },
      }),
      stripPages(7704),
      http.put(api('/reader/series/:id/prefs'), async ({ request }) => {
        const { prefs } = (await request.json()) as { prefs: ReaderManifest['prefs'] }
        seriesPrefsSaves.push(prefs)
        return HttpResponse.json({ prefs, source: 'Series', profileId: null, pinnedProfileId: null, autoProfileId: 1 })
      }),
    ],
  },
  beforeEach: () => {
    seriesPrefsSaves.length = 0
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await waitFor(() => expect(canvasElement.querySelector('.reader-continuous')).not.toBeNull())
    await userEvent.keyboard('1')
    await waitFor(() => expect(seriesPrefsSaves.at(-1)).toMatchObject({ mode: 'paged', autoWebtoon: false }))
    await waitFor(() => expect(canvasElement.querySelector('.reader-continuous')).toBeNull())
  },
}

const offsetWrites: { pageIndex: number; pageOffset?: number }[] = []

/** Pauses while scrolling down one tall page are not writes of their own; reaching the next page is. */
export const ScrollingWithinATallPageWaitsToSave: Story = {
  parameters: {
    ...open(7790),
    msw: [
      withManifest({
        ...chapters[3040],
        chapterId: 7790,
        prefs: { ...chapters[3040].prefs, fit: 'width', maxWidth: 900, pageGap: 0, adaptiveScroll: false },
      }),
      http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
        // A story before this one can still be flushing its own chapter as it unmounts.
        if (params.id === '7790') offsetWrites.push((await request.json()) as { pageIndex: number; pageOffset?: number })
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  },
  beforeEach: () => {
    offsetWrites.length = 0
    setProgressDebounceForTest(100, 5000)
    return () => setProgressDebounceForTest(null, null)
  },
  play: async ({ canvas, canvasElement }) => {
    const image = await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    await waitFor(() => expect(image).toHaveAttribute('data-loaded', 'true'))
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(image.getBoundingClientRect().height).toBeGreaterThan(surface.clientHeight * 1.3))
    const pause = () => new Promise((resolve) => setTimeout(resolve, 250))
    // Pages that load late move the reader to another page while the layout settles, and that is saved.
    await pause()
    offsetWrites.length = 0
    surface.scrollTop = 150
    await pause()
    surface.scrollTop = 300
    await pause()
    await expect(offsetWrites).toHaveLength(0)
    surface.scrollTop += image.getBoundingClientRect().height
    await waitFor(() => expect(offsetWrites.some((write) => write.pageIndex === 1)).toBe(true), { timeout: 3000 })
  },
}

/** Narrowing the strip leaves the same spot of the same page at the top of the screen. */
export const ContinuousKeepsItsPlaceWhenThePagesResize: Story = {
  parameters: {
    ...open(7791),
    msw: [
      withManifest({
        ...chapters[3040],
        chapterId: 7791,
        prefs: { ...chapters[3040].prefs, fit: 'width', maxWidth: 0, pageGap: 0, adaptiveScroll: false },
      }),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    const second = await canvas.findByRole('img', { name: 'Chapter 40 - page 2' })
    await waitFor(() => expect(second).toHaveAttribute('data-loaded', 'true'))
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    const share = () => {
      const box = second.getBoundingClientRect()
      return (surface.getBoundingClientRect().top - box.top) / box.height
    }
    surface.scrollTop += second.getBoundingClientRect().top - surface.getBoundingClientRect().top + second.getBoundingClientRect().height * 0.4
    await waitFor(() => expect(share()).toBeCloseTo(0.4, 1))
    const height = second.getBoundingClientRect().height
    await new Promise((resolve) => setTimeout(resolve, 100))
    const width = surface.clientWidth
    surface.style.right = `${Math.round(width / 2)}px`
    await waitFor(() => expect(second.getBoundingClientRect().height).toBeLessThan(height * 0.7))
    await waitFor(() => expect(Math.abs(share() - 0.4)).toBeLessThan(0.02))
  },
}

/** Space reads to the bottom of a page taller than the screen before it turns, and the arrows scroll it unclicked. */
export const SpaceScrollsATallPageFirst: Story = {
  parameters: {
    ...open(7792),
    msw: [
      withManifest({
        ...chapters[1132],
        chapterId: 7792,
        resumePage: 0,
        prefs: { ...chapters[1132].prefs, mode: 'paged', fit: 'width', maxWidth: 0, autoWebtoon: false },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 1' })
    const surface = canvasElement.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(surface.scrollHeight).toBeGreaterThan(surface.clientHeight * 1.2))
    await userEvent.keyboard('{ArrowDown}')
    await expect(surface).toHaveFocus()
    for (let press = 0; press < 12; press++) {
      const { scrollTop, scrollHeight, clientHeight } = surface
      if (scrollHeight - clientHeight - scrollTop <= 2) break
      await userEvent.keyboard(' ')
      await waitFor(() => expect(surface.scrollTop).toBeGreaterThan(scrollTop))
      await expect(canvas.getByRole('img', { name: 'Chapter 132 - page 1' })).toBeInTheDocument()
      await new Promise((resolve) => setTimeout(resolve, 400))
    }
    await userEvent.keyboard(' ')
    await canvas.findByRole('img', { name: 'Chapter 132 - page 2' })
  },
}

const progressWrites: { pageIndex: number; completed?: boolean }[] = []

const nextChapterWrites: string[] = []
let openNextChapter: () => void = () => {}

/**
 * The last page stays while the next chapter loads, as a picture only: keys do nothing yet, nothing
 * about the old page is written to the new chapter, and a card says that it is loading. The same card
 * then names the chapter.
 */
export const NextChapterKeepsThePage: Story = {
  parameters: {
    ...open(7810),
    msw: [
      http.get(api('/reader/chapter/:id'), async ({ params }) => {
        if (params.id === '7810') {
          return HttpResponse.json({
            ...chapters[1132],
            chapterId: 7810,
            resumePage: 17,
            nextChapterId: 7811,
            prefs: { ...chapters[1132].prefs, autoNextChapter: true, showPageNumber: true },
          })
        }
        await new Promise<void>((resolve) => (openNextChapter = resolve))
        return HttpResponse.json({
          ...chapters[1132],
          chapterId: 7811,
          label: 'Chapter 133',
          number: 133,
          resumePage: 0,
          previousChapterId: 7810,
          nextChapterId: null,
          prefs: { ...chapters[1132].prefs, showPageNumber: true },
        })
      }),
      http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
        if (params.id === '7811') nextChapterWrites.push(`page ${((await request.json()) as { pageIndex: number }).pageIndex}`)
        return new HttpResponse(null, { status: 204 })
      }),
      http.put(api('/reader/chapter/:id/bookmark/:page'), ({ params }) => {
        nextChapterWrites.push(`bookmark ${params.id}/${params.page}`)
        return HttpResponse.json({ bookmarked: true })
      }),
    ],
  },
  beforeEach: () => {
    nextChapterWrites.length = 0
    setProgressDebounceForTest(50, 50)
    return () => {
      openNextChapter()
      setProgressDebounceForTest(null, null)
    }
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    const held = () => canvasElement.querySelector<HTMLElement>('.reader-held')
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 18' })).toBeVisible()
    await userEvent.keyboard('{ArrowLeft}')
    await waitFor(() => expect(held()?.querySelector('canvas')).toBeVisible())
    await expect(canvasElement.querySelector('.reader-page-skeleton')).toBeNull()
    await userEvent.keyboard('b{ArrowLeft}{ArrowRight}{End}')
    const card = () => canvasElement.querySelector<HTMLElement>('.reader-chapter-banner')
    await waitFor(() => expect(card()).toHaveTextContent('Loading…'))
    await expect(canvasElement.querySelector('.reader-opening-veil')).toHaveAttribute('data-on')
    const opened = card()
    openNextChapter()
    await expect(await canvas.findByRole('img', { name: 'Chapter 133 - page 1' })).toBeVisible()
    await waitFor(() => expect(held()).toBeNull())
    await expect(canvasElement.querySelector('.reader-opening-veil[data-on]')).toBeNull()
    await expect(card()).toBe(opened)
    await expect(card()).toHaveTextContent('Chapter 133')
    await expect(card()).toHaveTextContent('18 pages')
    await waitFor(() => expect(canvasElement.querySelector('.reader-page-badge')).toHaveTextContent('1 / 18'))
    await userEvent.keyboard('{ArrowLeft}')
    await waitFor(() => expect(nextChapterWrites).toEqual(['page 1']))
  },
}

let openNextStrip: () => void = () => {}

/** Continuous keeps the last screen too, as a picture of what was on it, until the next chapter's first page is there. */
export const NextStripKeepsTheScreen: Story = {
  parameters: {
    ...open(7820),
    msw: [
      http.get(api('/reader/chapter/:id'), async ({ params }) => {
        if (params.id !== '7820') await new Promise<void>((resolve) => (openNextStrip = resolve))
        return HttpResponse.json({
          ...chapters[1132],
          chapterId: Number(params.id),
          label: params.id === '7820' ? 'Chapter 132' : 'Chapter 133',
          resumePage: params.id === '7820' ? 9 : 0,
          nextChapterId: 7821,
          previousChapterId: 7820,
          prefs: { ...chapters[1132].prefs, mode: 'vertical', autoWebtoon: false, preload: 0 },
        })
      }),
    ],
  },
  beforeEach: () => () => openNextStrip(),
  play: async ({ canvas, canvasElement, userEvent }) => {
    const held = () => canvasElement.querySelector<HTMLElement>('.reader-held')
    const page = await canvas.findByRole('img', { name: 'Chapter 132 - page 10' })
    await waitFor(() => expect(page).toHaveAttribute('data-loaded'))
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: /next chapter/i }))
    await waitFor(() => expect(held()?.querySelector('.reader-held-strip canvas')).toBeVisible())
    await expect(held()!.querySelectorAll('canvas').length).toBeLessThan(6)
    await expect(canvasElement.querySelector('.reader-page-skeleton')).toBeNull()
    openNextStrip()
    await waitFor(() => expect(held()).toBeNull(), { timeout: 4000 })
    await expect(await canvas.findByRole('img', { name: 'Chapter 133 - page 1' })).toHaveAttribute('data-loaded')
  },
}

/** The first half of a wide last page is not the end: the chapter completes on the second half. */
export const SplitLastPageCompletesOnItsSecondHalf: Story = {
  parameters: {
    ...open(7705),
    msw: [
      withManifest({
        ...chapters[1132],
        chapterId: 7705,
        resumePage: 15,
        prefs: { ...chapters[1132].prefs, splitWide: 'split' },
      }),
      spreadPages(7705),
      http.put(api('/reader/chapter/:id/progress'), async ({ request }) => {
        progressWrites.push((await request.json()) as { pageIndex: number; completed?: boolean })
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  },
  beforeEach: () => {
    progressWrites.length = 0
    setProgressDebounceForTest(100, 5000)
    return () => setProgressDebounceForTest(null, null)
  },
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 16' })
    for (let turn = 0; turn < 4; turn++) await userEvent.keyboard('{ArrowLeft}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 18' })).style.left).toBe('-100%')
    await waitFor(() => expect(progressWrites.some((write) => write.pageIndex === 16)).toBe(true))
    await expect(progressWrites.every((write) => write.pageIndex < 17 && !write.completed)).toBe(true)
    await userEvent.keyboard('{ArrowLeft}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 18' })).style.left).toBe('0%')
    await waitFor(() => expect(progressWrites.some((write) => write.pageIndex === 17)).toBe(true))
  },
}

/** A page reached while scrolling starts on its first half once the layout is paged again. */
export const PageFromTheStripStartsOnTheFirstHalf: Story = {
  parameters: {
    ...open(7706),
    msw: [
      withManifest({ ...chapters[1132], chapterId: 7706, prefs: { ...chapters[1132].prefs, splitWide: 'split' } }),
      spreadPages(7706),
    ],
  },
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    await userEvent.keyboard('{ArrowLeft}')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).style.left).toBe('0%')
    await userEvent.keyboard('3')
    await userEvent.keyboard('1')
    await expect((await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).style.left).toBe('-100%')
  },
}

export const DoublePage: Story = {
  parameters: open(1201),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 1' })
    // The cover stands alone; the next turn shows pages 2 and 3 side by side.
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 2' })).toBeVisible()
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 3' })).toBeVisible()
  },
}

/** A printed spread on page 7 means the six pages before it pair up from page 1. */
export const DoublePageBeforeSpread: Story = {
  parameters: {
    ...open(1201),
    msw: {
      handlers: [
        withManifest({
          ...chapters[1201],
          pageSizes: Array.from({ length: 20 }, (_, i): [number, number] => (i === 6 ? [1600, 1200] : [800, 1200])),
        }),
      ],
    },
  },
  play: async ({ canvas, userEvent }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 1' })).toBeVisible()
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 2' })).toBeVisible()
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 3' })).toBeVisible()
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 4' })).toBeVisible()
  },
}

/** S moves the pairs by one and back, and the counter names both pages on screen. */
export const ShiftedPairs: Story = {
  parameters: open(1201),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 1' })
    await userEvent.keyboard('{ArrowLeft}')
    await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 3' })
    await userEvent.keyboard('s')
    await expect(await canvas.findByRole('img', { name: 'Chapter 1: The first letter - page 1' })).toBeVisible()
    await waitFor(() => expect(canvas.queryByRole('img', { name: 'Chapter 1: The first letter - page 3' })).toBeNull())
    await summonChrome({ canvasElement, userEvent })
    await expect(await canvas.findByText('1-2 / 20')).toBeVisible()
    await userEvent.click(await canvas.findByRole('button', { name: 'Reader settings' }))
    const body = within(canvasElement.ownerDocument.body)
    const shift = await body.findByRole('switch', { name: /^Shift page pairs by one/ })
    await expect(shift).toBeChecked()
    await userEvent.click(shift)
    await expect(await canvas.findByText('2-3 / 20')).toBeVisible()
  },
}

/** Auto-advance is off for this series, so running off the last page lands on the end screen. */
export const EndOfChapter: Story = {
  parameters: open(6019),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 19 - page 14' })
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('heading', { name: 'Chapter 19' })).toBeVisible()
    await expect(await canvas.findByText("Chapters 20 to 21 aren't downloaded, so this skips them.", { exact: false })).toBeInTheDocument()
    await expect(await canvas.findByRole('button', { name: /Read Chapter 22/ })).toBeVisible()
  },
}

/** A quick second press on the last page stops at the end screen instead of carrying on into Chapter 22. */
export const DoublePressStopsAtTheEnd: Story = {
  parameters: open(6019),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 19 - page 14' })
    await userEvent.keyboard('{ArrowLeft}{ArrowLeft}')
    await new Promise((resolve) => setTimeout(resolve, 500))
    await expect(await canvas.findByRole('heading', { name: 'Chapter 19' })).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /Read Chapter 22/ })).toBeVisible()
  },
}

const gapManifest = (chapterId: number) =>
  withManifest({ ...chapters[6019], chapterId, prefs: { ...chapters[6019].prefs, autoNextChapter: true } })

/** Auto-advance is on, but chapters 20 and 21 are missing, so it stops instead of opening Chapter 22. */
export const AutoAdvanceStopsAtMissingChapters: Story = {
  parameters: { ...open(7710), msw: [gapManifest(7710)] },
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 19 - page 14' })
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('heading', { name: 'Chapter 19' })).toBeVisible()
    await expect(await canvas.findByText("Chapters 20 to 21 aren't downloaded, so this skips them.")).toBeVisible()
    await expect(await canvas.findByRole('button', { name: /Read Chapter 22/ })).toBeVisible()
  },
}

/** Continuous goes past its end by its own path: the bottom tap band scrolls down, then stops the same way. */
export const ContinuousStopsAtMissingChapters: Story = {
  parameters: {
    ...open(7712),
    msw: [
      withManifest({
        ...chapters[3040],
        chapterId: 7712,
        pageCount: 2,
        resumePage: 1,
        nextChapterId: 3042,
        nextChapterLabel: 'Chapter 42',
        nextChapterNumber: 42,
        prefs: { ...chapters[3040].prefs, autoNextChapter: true },
      }),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 2' })
    await waitFor(
      async () => {
        if (!canvasElement.querySelector('.reader-end')) await userEvent.keyboard(' ')
        await expect(canvasElement.querySelector('.reader-end')).not.toBeNull()
      },
      { timeout: 8000, interval: 300 },
    )
    await expect(await canvas.findByText("Chapter 41 isn't downloaded, so this skips it.")).toBeVisible()
  },
}

const skipWrites: { completed?: boolean }[] = []

/** The toolbar's next chapter button stops at the same screen, and leaving from mid-chapter doesn't mark it read. */
export const ToolbarNextStopsAtMissingChapters: Story = {
  parameters: {
    ...open(7711),
    msw: [
      withManifest({
        ...chapters[6019],
        chapterId: 7711,
        resumePage: 4,
        prefs: { ...chapters[6019].prefs, autoNextChapter: true },
      }),
      http.put(api('/reader/chapter/:id/progress'), async ({ params, request }) => {
        if (params.id === '7711') skipWrites.push((await request.json()) as { completed?: boolean })
        return new HttpResponse(null, { status: 204 })
      }),
    ],
  },
  beforeEach: () => {
    skipWrites.length = 0
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 19 - page 5' })
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: /^Next chapter/ }))
    // A second press right away doesn't carry on past the warning.
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByText("Chapters 20 to 21 aren't downloaded, so this skips them.")).toBeVisible()
    // "Stay here" goes back to the page the button was pressed on.
    await userEvent.click(await canvas.findByRole('button', { name: 'Stay here' }))
    await expect(await canvas.findByRole('img', { name: 'Chapter 19 - page 5' })).toBeVisible()
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: /^Next chapter/ }))
    await userEvent.click(await canvas.findByRole('button', { name: /Read Chapter 22/ }))
    await waitFor(() => expect(skipWrites.length).toBeGreaterThan(0))
    await expect(skipWrites.some((write) => write.completed)).toBe(false)
  },
}

/** Mid-strip, "Stay here" comes back to the same place, not the top of the page. */
export const ContinuousToolbarNextKeepsThePlace: Story = {
  parameters: {
    ...open(7713),
    msw: [withManifest({ ...chapters[3040], chapterId: 7713, nextChapterId: 3042, nextChapterLabel: 'Chapter 42', nextChapterNumber: 42 })],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 40 - page 1' })
    const surface = () => canvasElement.querySelector<HTMLElement>('.reader-surface')!
    await waitFor(() => expect(surface().scrollHeight).toBeGreaterThan(surface().clientHeight * 3))
    await userEvent.keyboard('  ')
    await waitFor(() => expect(surface().scrollTop).toBeGreaterThan(surface().clientHeight * 0.8))
    await new Promise((resolve) => setTimeout(resolve, 400))
    const place = surface().scrollTop
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: /^Next chapter/ }))
    await userEvent.click(await canvas.findByRole('button', { name: 'Stay here' }))
    await waitFor(() => expect(Math.abs(surface().scrollTop - place)).toBeLessThan(8))
  },
}

export const StayHereAfterTheEnd: Story = {
  parameters: open(6019),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 19 - page 14' })
    await userEvent.keyboard('{ArrowLeft}')
    await userEvent.click(await canvas.findByRole('button', { name: 'Stay here' }))
    await expect(await canvas.findByRole('img', { name: 'Chapter 19 - page 14' })).toBeVisible()
  },
}

export const EndOfFinishedSeries: Story = {
  parameters: open(2096),
  play: async ({ canvas, canvasElement, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 96: The ninth bowl - page 24' })
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByText("You're caught up")).toBeVisible()
    const end = within(canvasElement.querySelector<HTMLElement>('.reader-end')!)
    await expect(await end.findByRole('link', { name: 'Back to series' })).toBeVisible()
  },
}

export const EndWithMoreChaptersWanted: Story = {
  parameters: {
    ...open(1142),
    // The shared queue has downloads for this series, which the screen lists instead.
    msw: [http.get(api('/queue'), () => HttpResponse.json({ items: [], total: 0, page: 1, pageSize: 200 }))],
  },
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 142 - page 12' })
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByText('8 more chapters are wanted. They show up here once they download.')).toBeVisible()
  },
}

export const OneShot: Story = {
  parameters: open(9001),
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Special: Midnight edition - page 1' })).toBeVisible()
  },
}

export const NightReading: Story = {
  parameters: {
    ...open(1132),
    msw: [
      withManifest({
        ...chapters[1132],
        prefs: { ...chapters[1132].prefs, dim: 35, filter: 'sepia', background: '#000000', showPageNumber: true },
      }),
    ],
  },
}

/** Notes beside the page on a white ground: the margin's own text turns dark, in sentence case. */
export const NotesBesideOnAWhiteGround: Story = {
  parameters: {
    ...open(1132),
    msw: [withManifest({ ...chapters[1132], prefs: { ...chapters[1132].prefs, background: '#ffffff' }, resumePage: 1 })],
  },
  play: async ({ canvasElement }) => {
    const head = await waitFor(() => {
      const found = canvasElement.querySelector<HTMLElement>('.notes-margin-head')
      if (!found) throw new Error('No notes margin yet')
      return found
    })
    await expect(getComputedStyle(head).textTransform).toBe('none')
    // Dark ink on the white ground, from the reader inks the margin flips.
    const [r, g, b] = getComputedStyle(head).color.match(/[\d.]+/g)!.map(Number)
    await expect(Math.max(r, g, b)).toBeLessThan(80)
  },
}

export const LeftToRightWithPageBadge: Story = {
  parameters: {
    ...open(1132),
    msw: [
      withManifest({
        ...chapters[1132],
        prefs: { ...chapters[1132].prefs, direction: 'ltr', fit: 'width' },
        previousChapterId: null,
        resumePage: 0,
      }),
    ],
  },
  play: async ({ canvas, canvasElement }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 1' })
    await waitFor(() => expect(canvasElement.querySelector('.reader-page-badge')).toHaveTextContent('1 / 18'))
  },
}

export const Mobile: Story = {
  parameters: { ...open(1132), viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
  play: async ({ canvas }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })).toBeVisible()
  },
}

export const MobileWebtoon: Story = {
  parameters: { ...open(3040), viewport: { defaultViewport: 'mobile1' } },
  globals: { viewport: { value: 'mobile1', isRotated: false } },
}

export const Loading: Story = {
  parameters: { ...open(1132), msw: [http.get(api('/reader/chapter/:id'), () => neverResolve())] },
}

export const NoReadableFile: Story = {
  parameters: open(9999),
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('This chapter has no readable file')).toBeVisible()
    await expect(await canvas.findByRole('link', { name: 'Back to library' })).toBeVisible()
  },
}

/** The chapter before can't be opened, and its page leads back into this one, where the page keys still change chapter. */
export const BackFromAnUnreadableChapter: Story = {
  parameters: {
    ...open(7721),
    msw: [
      http.get(api('/reader/chapter/:id'), ({ params }) => {
        if (params.id === '7720') {
          return HttpResponse.json(
            {
              code: 'error.reader.chapterNotReadable',
              error: 'Not readable',
              seriesId: 1,
              seriesTitle: 'Glass Harbour',
              seriesCoverUrl: null,
              label: 'Ch.131',
              hasFile: true,
              nextChapterId: 7721,
              nextChapterLabel: 'Ch.132',
            },
            { status: 404 },
          )
        }
        const next = params.id === '7722'
        return HttpResponse.json({
          ...chapters[1132],
          chapterId: Number(params.id),
          label: next ? 'Chapter 133' : 'Chapter 132',
          number: next ? 133 : 132,
          resumePage: next ? 0 : 17,
          previousChapterId: next ? 7721 : 7720,
          nextChapterId: next ? null : 7722,
          nextChapterLabel: next ? null : 'Chapter 133',
          nextChapterNumber: next ? null : 133,
          prefs: { ...chapters[1132].prefs, autoNextChapter: true },
        })
      }),
      http.put(api('/reader/chapter/:id/progress'), () => new HttpResponse(null, { status: 204 })),
    ],
  },
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 18' })).toBeVisible()
    await summonChrome({ canvasElement, userEvent })
    await userEvent.click(await canvas.findByRole('button', { name: /^Previous chapter/ }))
    await userEvent.click(await canvas.findByRole('link', { name: 'Read Ch. 132' }))
    await expect(await canvas.findByRole('img', { name: 'Chapter 132 - page 18' })).toBeVisible()
    await userEvent.keyboard('{ArrowLeft}')
    await expect(await canvas.findByRole('img', { name: 'Chapter 133 - page 1' })).toBeVisible()
  },
}

/** Try again hands over to the loading page while the chapter reloads, so it can't be pressed twice. */
export const LoadFailed: Story = {
  parameters: {
    ...open(1132),
    msw: [failOnceThenHang(() => failWith(500, 'The archive could not be opened'))],
  },
  beforeEach: resetChapterRequests,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByText('Could not load this chapter')).toBeVisible()
    const retry = await canvas.findByRole('button', { name: 'Try again' })
    await userEvent.click(retry)
    await waitFor(() => expect(retry).not.toBeInTheDocument())
    await expect(canvasElement.querySelector('.reader-page-skeleton')).not.toBeNull()
  },
}

/** A chapter that isn't saved on this device can still be tried again once the connection is back. */
export const NotAvailableOffline: Story = {
  parameters: {
    ...open(1132),
    msw: [failOnceThenHang(() => failWith(503, 'Not available offline', 'offline.unavailable'))],
  },
  beforeEach: resetChapterRequests,
  play: async ({ canvas, canvasElement, userEvent }) => {
    await expect(await canvas.findByRole('heading', { level: 1, name: 'Not available offline' })).toBeVisible()
    await expect(canvas.getByRole('link', { name: 'Back to library' })).toBeVisible()
    const retry = await canvas.findByRole('button', { name: 'Try again' })
    await userEvent.click(retry)
    await waitFor(() => expect(retry).not.toBeInTheDocument())
    await expect(canvasElement.querySelector('.reader-page-skeleton')).not.toBeNull()
  },
}

export const PageFailsToLoad: Story = {
  parameters: {
    ...open(4404),
    msw: [http.get(api('/reader/chapter/4404/page/:n'), () => new HttpResponse(null, { status: 500 }))],
  },
  play: async ({ canvas }) => {
    await expect(await canvas.findByText('This page failed to load.')).toBeVisible()
    await expect(await canvas.findByRole('button', { name: 'Try again' })).toBeVisible()
  },
}

export const BookmarkKeysStepBetweenBookmarks: Story = {
  parameters: open(1132),
  play: async ({ canvas, userEvent }) => {
    await canvas.findByRole('img', { name: 'Chapter 132 - page 6' })
    // The fixture bookmarks pages 4 and 10; the reader resumes on 6.
    await userEvent.keyboard('.')
    await expect(await canvas.findByText('Page 10 of 18')).toBeInTheDocument()
    await userEvent.keyboard('.')
    await expect(canvas.getByText('Page 10 of 18')).toBeInTheDocument()
    await userEvent.keyboard(',')
    await expect(await canvas.findByText('Page 4 of 18')).toBeInTheDocument()
  },
}
